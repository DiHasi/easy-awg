using Fido2NetLib;

namespace AwgEasy.Control;

internal sealed class PasskeySite(ControlOptions options)
{
    public Uri? Origin { get; } = Parse(options.PasskeyOrigin);

    public string? Address => Origin?.GetLeftPart(UriPartial.Authority);

    public IFido2? Verifier { get; } = Parse(options.PasskeyOrigin) is { } origin
        ? new Fido2(new Fido2Configuration
        {
            RPID = origin.IdnHost,
            RPName = "AWG Easy",
            Origins = new HashSet<string>(StringComparer.Ordinal) { origin.GetLeftPart(UriPartial.Authority) }
        })
        : null;

    public bool Matches(HttpRequest request)
        => Origin is { } origin
           && request.IsHttps
           && string.Equals(request.Host.Host, origin.IdnHost, StringComparison.OrdinalIgnoreCase)
           && (request.Host.Port ?? 443) == origin.Port;

    public bool AllowsPost(HttpRequest request)
        => Matches(request) && string.Equals(request.Headers.Origin, Address, StringComparison.Ordinal);

    public static Uri? Parse(string? value)
        => Uri.TryCreate(value, UriKind.Absolute, out var origin)
           && origin.Scheme == Uri.UriSchemeHttps && origin.HostNameType == UriHostNameType.Dns
           && origin.UserInfo.Length == 0
           && (string.Equals(value, origin.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase)
               || string.Equals(value, origin.GetLeftPart(UriPartial.Authority) + "/", StringComparison.OrdinalIgnoreCase)
               || IsExplicitDefaultPort(value, origin))
            ? origin
            : null;

    private static bool IsExplicitDefaultPort(string value, Uri origin)
        => origin.IsDefaultPort
           && string.Equals(value.TrimEnd('/'), origin.GetLeftPart(UriPartial.Authority) + ":443", StringComparison.OrdinalIgnoreCase)
           && origin.AbsolutePath == "/";
}
