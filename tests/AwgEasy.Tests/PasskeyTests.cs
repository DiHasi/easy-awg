using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwgEasy.Contracts;
using AwgEasy.Control;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;

namespace AwgEasy.Tests;

public sealed class PasskeyTests
{
    private const string Origin = "https://panel.example.test:8443";
    private const string LoginPath = "/api/auth/passkeys";
    private const string KeysPath = "/api/admins/passkeys";
    private const string Password = ControlPlaneFixture.AdminPassword;
    private const string NewPassword = "another-correct-passphrase";

    [Fact]
    public async Task Discoverable_passkey_signs_in_and_the_attempt_is_single_use()
    {
        await using var panel = new ControlPlaneFixture { PasskeyOrigin = Origin };
        using var owner = await SignInAsync(panel);
        using var authenticator = new Authenticator();
        await RegisterAsync(owner, authenticator, "Work laptop");
        var saved = Assert.Single((await owner.GetFromJsonAsync<KeySummary[]>(KeysPath))!);
        Assert.Equal(authenticator.Id, saved.Id);
        Assert.Equal("Work laptop", saved.Name);

        using var browser = CreateBrowser(panel);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/auth/me")).StatusCode);
        var options = await BeginLoginAsync(browser);
        var assertion = authenticator.Assert(options);
        (await browser.PostAsJsonAsync(LoginPath + "/verify", assertion)).EnsureSuccessStatusCode();
        Assert.Equal(ControlPlaneFixture.AdminUser,
            (await browser.GetFromJsonAsync<SessionResponse>("/api/auth/me"))!.Username);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsJsonAsync(LoginPath + "/verify", assertion)).StatusCode);
    }

    [Fact]
    public async Task Requests_are_bound_to_origin_browser_and_time()
    {
        var clock = new ManualClock();
        await using var panel = new ControlPlaneFixture { PasskeyOrigin = Origin, Clock = clock };
        using var owner = await SignInAsync(panel);
        using var authenticator = new Authenticator();
        await RegisterAsync(owner, authenticator, "Windows Hello");
        using var browser = CreateBrowser(panel);
        using var otherBrowser = CreateBrowser(panel);
        using var wrongOrigin = CreateBrowser(panel, "https://panel.example.test");
        Assert.Equal(HttpStatusCode.Forbidden, (await wrongOrigin.PostAsync(LoginPath + "/options", null)).StatusCode);

        var options = await BeginLoginAsync(browser);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await otherBrowser.PostAsJsonAsync(LoginPath + "/verify", authenticator.Assert(options))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await browser.PostAsJsonAsync(LoginPath + "/verify",
                authenticator.Assert(options, origin: "https://elsewhere.test"))).StatusCode);

        options = await BeginLoginAsync(browser);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await browser.PostAsJsonAsync(LoginPath + "/verify",
                authenticator.Assert(options, userHandle: "AQ"))).StatusCode);

        options = await BeginLoginAsync(browser);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await browser.PostAsJsonAsync(LoginPath + "/verify", authenticator.Assert(options, verified: false))).StatusCode);

        options = await BeginLoginAsync(browser);
        clock.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal(HttpStatusCode.BadRequest,
            (await browser.PostAsJsonAsync(LoginPath + "/verify", authenticator.Assert(options))).StatusCode);
    }

    [Fact]
    public async Task Revocation_and_password_changes_cut_off_new_passkey_sign_ins()
    {
        await using var panel = new ControlPlaneFixture { PasskeyOrigin = Origin };
        using var owner = await SignInAsync(panel);
        using var first = new Authenticator();
        using var second = new Authenticator();
        await RegisterAsync(owner, first, "Laptop");
        await RegisterAsync(owner, second, "Phone");
        Assert.Equal(HttpStatusCode.BadRequest, (await DeleteAsync(owner, first.Id, "wrong")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await DeleteAsync(owner, first.Id)).StatusCode);
        Assert.Equal(second.Id, Assert.Single((await owner.GetFromJsonAsync<KeySummary[]>(KeysPath))!).Id);
        using var browser = CreateBrowser(panel);
        Assert.Equal(HttpStatusCode.Unauthorized, await TryLoginAsync(browser, first));
        Assert.Equal(HttpStatusCode.OK, await TryLoginAsync(browser, second));

        using var pending = new Authenticator();
        var enrollment = await BeginRegistrationAsync(owner, "Pending key");
        (await owner.PostAsJsonAsync("/api/admins/password",
            new ChangePasswordRequest(Password, NewPassword))).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.BadRequest,
            (await owner.PostAsJsonAsync(KeysPath + "/verify", pending.Attest(enrollment))).StatusCode);
        Assert.Empty((await owner.GetFromJsonAsync<KeySummary[]>(KeysPath))!);
        Assert.Equal(HttpStatusCode.Unauthorized, await TryLoginAsync(browser, second));
    }

    [Fact]
    public async Task Another_operator_can_reset_the_password_and_revoke_the_account_keys()
    {
        await using var panel = new ControlPlaneFixture { PasskeyOrigin = Origin };
        using var owner = await SignInAsync(panel);
        (await owner.PostAsJsonAsync("/api/admins", new CreateAdminRequest("operator", Password))).EnsureSuccessStatusCode();
        using var another = await SignInAsync(panel, "operator");
        using var authenticator = new Authenticator();
        await RegisterAsync(another, authenticator, "Phone");
        (await owner.PutAsJsonAsync("/api/admins/operator/password", new ResetPasswordRequest(NewPassword))).EnsureSuccessStatusCode();
        using var browser = CreateBrowser(panel);
        Assert.Equal(HttpStatusCode.Unauthorized, await TryLoginAsync(browser, authenticator));
    }

    [Fact]
    public async Task Demo_cannot_enroll_and_password_sign_in_works_when_passkeys_are_disabled()
    {
        await using var disabled = new ControlPlaneFixture();
        using var signedIn = await SignInAsync(disabled);
        var status = await signedIn.GetFromJsonAsync<Status>(LoginPath + "/status");
        Assert.False(status!.Enabled);
        Assert.Equal(HttpStatusCode.Forbidden, (await signedIn.PostAsync(LoginPath + "/options", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await signedIn.GetAsync("/api/auth/me")).StatusCode);

        await using var panel = new ControlPlaneFixture { PasskeyOrigin = Origin };
        using var demo = await SignInAsync(panel, ControlPlaneFixture.DemoUser, ControlPlaneFixture.DemoPassword);
        Assert.Equal(HttpStatusCode.Forbidden, (await demo.PostAsJsonAsync(KeysPath + "/options",
            new { name = "Demo", currentPassword = ControlPlaneFixture.DemoPassword })).StatusCode);
    }

    [Fact]
    public async Task Keys_and_revocations_replicate_and_sign_in_survives_promotion()
    {
        await using var pair = await PanelPair.CreateAsync(passkeyOrigin: Origin);
        using var owner = await SignInAsync(pair.Active);
        using var standbyOwner = await SignInAsync(pair.Standby);
        using var key = new Authenticator();
        using var removed = new Authenticator();
        await RegisterAsync(owner, key, "Keep");
        await RegisterAsync(owner, removed, "Remove");
        await pair.SyncAsync();
        Assert.Equal(2, (await standbyOwner.GetFromJsonAsync<KeySummary[]>(KeysPath))!.Length);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await DeleteAsync(standbyOwner, key.Id)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await DeleteAsync(owner, removed.Id)).StatusCode);
        await pair.SyncAsync();
        Assert.Equal(key.Id, Assert.Single((await standbyOwner.GetFromJsonAsync<KeySummary[]>(KeysPath))!).Id);
        using var standbyBrowser = CreateBrowser(pair.Standby);
        Assert.Equal(HttpStatusCode.OK, await TryLoginAsync(standbyBrowser, key));
        await pair.PromoteStandbyAsync();
        using var promotedBrowser = CreateBrowser(pair.Standby);
        Assert.Equal(HttpStatusCode.Unauthorized, await TryLoginAsync(promotedBrowser, removed));
        Assert.Equal(HttpStatusCode.OK, await TryLoginAsync(promotedBrowser, key));
    }

    [Fact]
    public async Task Backup_restore_recovers_keys_and_version_one_restores_without_them()
    {
        await using var panel = new ControlPlaneFixture { PasskeyOrigin = Origin };
        using var owner = await SignInAsync(panel);
        (await owner.PostAsJsonAsync("/api/clients", new CreateClientRequest("backup peer", null))).EnsureSuccessStatusCode();
        using var key = new Authenticator();
        await RegisterAsync(owner, key, "Backup key");
        var backup = (await owner.GetFromJsonAsync<FleetBackupFile>("/api/fleet/export"))!;
        Assert.Equal(HttpStatusCode.NoContent, (await DeleteAsync(owner, key.Id)).StatusCode);
        const string restore = "/api/fleet/restore?replace=true";
        (await owner.PostAsJsonAsync(restore, backup)).EnsureSuccessStatusCode();
        using var browser = CreateBrowser(panel);
        Assert.Equal(HttpStatusCode.OK, await TryLoginAsync(browser, key));

        var previous = backup with
        {
            Snapshot = backup.Snapshot with
            {
                SchemaVersion = 1,
                Admins = backup.Snapshot.Admins.Select(admin => admin with { Passkeys = null, PasskeyUserHandle = null }).ToArray()
            }
        };
        (await owner.PostAsJsonAsync(restore, previous)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, await TryLoginAsync(browser, key));
    }

    private static HttpClient CreateBrowser(ControlPlaneFixture panel, string origin = Origin)
    {
        var client = panel.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(Origin) });
        client.DefaultRequestHeaders.Add("Origin", origin);
        return client;
    }

    private static async Task<HttpClient> SignInAsync(
        ControlPlaneFixture panel, string username = ControlPlaneFixture.AdminUser, string password = Password)
    {
        var browser = CreateBrowser(panel);
        (await browser.PostAsJsonAsync("/api/auth/login", new LoginRequest(username, password))).EnsureSuccessStatusCode();
        return browser;
    }

    private static async Task<OptionsResponse> BeginLoginAsync(HttpClient browser)
    {
        using var response = await browser.PostAsync(LoginPath + "/options", null);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<OptionsResponse>())!;
    }

    private static async Task<OptionsResponse> BeginRegistrationAsync(HttpClient browser, string name)
    {
        using var response = await browser.PostAsJsonAsync(KeysPath + "/options", new { name, currentPassword = Password });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<OptionsResponse>())!;
    }

    private static async Task RegisterAsync(HttpClient browser, Authenticator authenticator, string name)
    {
        var options = await BeginRegistrationAsync(browser, name);
        using var response = await browser.PostAsJsonAsync(KeysPath + "/verify", authenticator.Attest(options));
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
    }

    private static async Task<HttpStatusCode> TryLoginAsync(HttpClient browser, Authenticator authenticator)
    {
        var options = await BeginLoginAsync(browser);
        using var response = await browser.PostAsJsonAsync(LoginPath + "/verify", authenticator.Assert(options));
        return response.StatusCode;
    }

    private static async Task<HttpResponseMessage> DeleteAsync(HttpClient browser, string id, string password = Password)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"{KeysPath}/{id}")
        {
            Content = JsonContent.Create(new { currentPassword = password })
        };
        return await browser.SendAsync(request);
    }

    private sealed record Status(bool Enabled);
    private sealed record KeySummary(string Id, string Name);
    private sealed record OptionsResponse(string AttemptId, JsonElement Options);

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan span) => _now += span;
    }

    private sealed class Authenticator : IDisposable
    {
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private readonly byte[] _id = RandomNumberGenerator.GetBytes(32);
        private uint _counter;
        private string? _userHandle;
        private string? _rpId;

        public string Id => WebEncoders.Base64UrlEncode(_id);

        public object Attest(OptionsResponse flow)
        {
            _rpId = flow.Options.GetProperty("rp").GetProperty("id").GetString();
            _userHandle = flow.Options.GetProperty("user").GetProperty("id").GetString();
            var point = _key.ExportParameters(false).Q;
            // A COSE EC2 key with ES256, P-256, and the x/y coordinates.
            byte[] cose = [0xa5, 0x01, 0x02, 0x03, 0x26, 0x20, 0x01, 0x21, 0x58, 0x20,
                ..point.X!, 0x22, 0x58, 0x20, ..point.Y!];
            byte[] authData = [..AuthData(0x45, 0), ..new byte[16], 0, (byte)_id.Length, .._id, ..cose];
            // CBOR map with fmt "none", authData, and an empty attStmt.
            byte[] attestation = [0xa3, 0x63, .."fmt"u8, 0x64, .."none"u8, 0x68, .."authData"u8,
                0x58, (byte)authData.Length, ..authData, 0x67, .."attStmt"u8, 0xa0];

            return Credential(flow, new
            {
                clientDataJSON = WebEncoders.Base64UrlEncode(ClientData(flow, "webauthn.create", Origin)),
                attestationObject = WebEncoders.Base64UrlEncode(attestation),
                transports = new[] { "internal" }
            });
        }

        public object Assert(OptionsResponse flow, string origin = Origin, string? userHandle = null, bool verified = true)
        {
            var clientData = ClientData(flow, "webauthn.get", origin);
            var authenticatorData = AuthData(verified ? (byte)5 : (byte)1, ++_counter);
            byte[] signed = [..authenticatorData, ..SHA256.HashData(clientData)];
            return Credential(flow, new
            {
                clientDataJSON = WebEncoders.Base64UrlEncode(clientData),
                authenticatorData = WebEncoders.Base64UrlEncode(authenticatorData),
                signature = WebEncoders.Base64UrlEncode(_key.SignData(signed, HashAlgorithmName.SHA256,
                    DSASignatureFormat.Rfc3279DerSequence)),
                userHandle = userHandle ?? _userHandle
            });
        }

        private object Credential(OptionsResponse flow, object response) => new
        {
            flow.AttemptId,
            credential = new { id = Id, rawId = Id, type = "public-key", response, clientExtensionResults = new { } }
        };

        private static byte[] ClientData(OptionsResponse flow, string type, string origin)
            => JsonSerializer.SerializeToUtf8Bytes(new
            {
                type, origin, challenge = flow.Options.GetProperty("challenge").GetString(), crossOrigin = false
            });

        private byte[] AuthData(byte flags, uint counter)
        {
            var data = new byte[37];
            SHA256.HashData(Encoding.UTF8.GetBytes(_rpId!), data);
            data[32] = flags;
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(33), counter);
            return data;
        }

        public void Dispose() => _key.Dispose();
    }
}
