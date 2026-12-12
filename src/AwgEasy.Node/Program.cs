using System.Text.Json;
using System.Text.Json.Serialization;
using AwgEasy.Contracts;
using AwgEasy.Node;

// Dry run: verify a bundle and print the config it would produce, touching nothing.
// Lets a node be validated before it is ever pointed at a live fleet, and makes the
// render/verify path testable on a machine with no awg tooling.
if (DryRun.TryHandle(args, out var exitCode))
{
    return exitCode;
}

var builder = WebApplication.CreateSlimBuilder(args);

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, NodeJsonContext.Default);
});

var options = NodeOptions.FromEnvironment();
builder.WebHost.UseUrls(options.HealthUrl);

builder.Services.AddSingleton(options);
// Two minutes, matching the handler rotation IHttpClientFactory would have done if these clients
// were not held by hosted services, and in the same ballpark as the TTL a failover record is
// served with. It never interrupts a request in flight - it only stops a connection being reused
// past that age - so the cost is one extra handshake every couple of minutes.
var agentConnectionLifetime = TimeSpan.FromMinutes(2);

// Retires a pooled connection by age, which is the only thing that makes the agent follow a
// control plane that has moved.
//
// Without it the agent is pinned to whatever its hostname resolved to when the process started.
// SocketsHttpHandler drops a connection after a minute idle but never retires one for age, and
// the agent polls every twenty seconds, so the same socket is reused for the life of the process
// and the name is never resolved a second time. IHttpClientFactory's own handler rotation does
// not help here: these typed clients are taken into hosted services, which hold one instance -
// and so one handler - forever.
//
// A dead panel is not the dangerous case; the connection breaks and the next attempt resolves
// afresh. The dangerous case is a panel that is up and has been superseded: it answers 503 over
// a perfectly healthy socket, so nothing ever forces a new connection, and the node would sit
// there re-applying its cached bundle while the fleet it belongs to is being served elsewhere.
if (!options.IsNotifier)
{
    builder.Services.AddSingleton<AgentIdentityStore>();
    builder.Services.AddHttpClient<ControlPlaneClient>(client => client.Timeout = TimeSpan.FromSeconds(20))
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = agentConnectionLifetime
        });
}

if (options.IsNotifier)
{
    builder.Services.AddSingleton(NotifierSettings.FromEnvironment(options));
    // Telegram puts its bot token in the URL. Keep request URIs out of factory logs.
    builder.Services.AddHttpClient<NotificationDelivery>(client => client.Timeout = TimeSpan.FromSeconds(10))
        .RemoveAllLoggers()
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = agentConnectionLifetime
        });
    builder.Services.AddHostedService<NotifierLoop>();
}
else if (options.IsProbe)
{
    // A probe never receives a bundle and never touches awg0: none of the node's services are
    // registered, so nothing here can reach for the fleet configuration even by mistake.
    builder.Services.AddSingleton<TunnelTrafficCheck>();
    builder.Services.AddSingleton<HandshakeProbe>();
    builder.Services.AddSingleton<ProbeStatus>();
    builder.Services.AddHostedService<ProbeLoop>();
}
else
{
    builder.Services.AddSingleton<BundleStore>();
    builder.Services.AddSingleton<BundleAcceptor>();
    builder.Services.AddSingleton<EgressInterfaceResolver>();
    builder.Services.AddSingleton<EgressAddressResolver>();
    builder.Services.AddSingleton<EgressAddressReporter>();
    builder.Services.AddSingleton<AwgRuntime>();
    builder.Services.AddSingleton<AwgInterface>();
    builder.Services.AddSingleton<NodeHealth>();
    builder.Services.AddHttpClient<PublicIpResolver>(client =>
    {
        client.Timeout = TimeSpan.FromSeconds(10);
        // These services answer with one short line. Capping the buffer means a misconfigured URL that
        // serves a whole web page is a failed lookup rather than something the agent reads into memory.
        client.MaxResponseContentBufferSize = 4096;
    })
        // Same reason, different consequence: this answer is what the panel points the failover
        // record at, so an agent pinned to an echo service that has moved stops noticing that its
        // own address changed.
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = agentConnectionLifetime
        });
    builder.Services.AddHostedService<ReconcileService>();
}

var app = builder.Build();

// The only endpoint the agent serves, bound to loopback by default: the node opens no
// management surface to the internet.
if (options.IsNotifier)
{
    app.MapGet("/health", () => TypedResults.NoContent());
}
else if (options.IsProbe)
{
    app.MapGet("/health", (ProbeStatus status) => TypedResults.Ok(status.Snapshot()));
}
else
{
    app.MapGet("/health", (NodeHealth health) => TypedResults.Ok(health.Snapshot()));
}

if (!options.IsNotifier)
{
    app.Logger.LogInformation(
        "awg-node {Version} starting as {Role}. interface={Interface} state={State} control={Control}",
        AgentVersion.Current,
        options.Role,
        options.InterfaceName,
        options.StatePath,
        options.ControlUrl ?? "<offline>");
}

app.Run();
return 0;

internal static class DryRun
{
    public static bool TryHandle(string[] args, out int exitCode)
    {
        exitCode = 0;
        var index = Array.IndexOf(args, "--render-bundle");
        if (index < 0)
        {
            return false;
        }

        if (index + 1 >= args.Length)
        {
            Console.Error.WriteLine("Usage: awg-node --render-bundle <signed-bundle.json> [--control-key <base64url-spki>] [--egress <iface>]");
            exitCode = 2;
            return true;
        }

        var bundlePath = args[index + 1];
        var controlKey = ReadArg(args, "--control-key");
        var egress = ReadArg(args, "--egress") ?? "eth0";

        if (!File.Exists(bundlePath))
        {
            Console.Error.WriteLine($"Bundle file not found: {bundlePath}");
            exitCode = 2;
            return true;
        }

        var envelope = JsonSerializer.Deserialize(File.ReadAllText(bundlePath), NodeJsonContext.Default.SignedBundle);
        if (envelope is null)
        {
            Console.Error.WriteLine("Bundle file did not deserialize.");
            exitCode = 2;
            return true;
        }

        DesiredStateBundle bundle;
        if (controlKey is null)
        {
            Console.Error.WriteLine("WARNING: --control-key not given, signature NOT verified. Rendering payload as-is.");
            var json = Base64Url.Decode(envelope.Payload);
            bundle = JsonSerializer.Deserialize(json, NodeJsonContext.Default.DesiredStateBundle)!;
        }
        else
        {
            using var key = BundleSigning.ImportPublicKey(controlKey);
            if (!BundleSigning.TryVerify(envelope, key, envelope.KeyId, ContractsJsonContext.Default.DesiredStateBundle, out bundle, out var signatureError))
            {
                Console.Error.WriteLine($"Signature check failed: {signatureError.Code} - {signatureError.Message}");
                exitCode = 1;
                return true;
            }

            Console.Error.WriteLine($"Signature OK (key {envelope.KeyId}).");
        }

        // A saved bundle, inspected by hand: the same reason a cached one is not expired on disk.
        if (!BundleGuard.TryAccept(bundle, appliedRevision: 0, bundle.NodeId, DateTimeOffset.UtcNow, out var guardError, BundleOrigin.Local))
        {
            Console.Error.WriteLine($"Bundle rejected: {guardError.Code} - {guardError.Message}");
            exitCode = 1;
            return true;
        }

        Console.Error.WriteLine($"Bundle accepted: revision {bundle.Revision}, {bundle.Peers.Length} peer(s).");
        Console.Error.WriteLine();
        Console.Out.Write(ServerConfigRenderer.Render(bundle, egress));
        return true;
    }

    private static string? ReadArg(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
}
