using System.Security.Cryptography;
using System.Text.Json;
using AwgEasy.Contracts;
using Fido2NetLib;
using Fido2NetLib.Objects;
using Fido2NetLib.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;

namespace AwgEasy.Control;

internal static class PasskeyApi
{
    public static void MapPasskeyAuth(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/auth/passkeys").AllowAnonymous();
        group.MapGet("/status", (HttpContext context, PasskeySite site) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return TypedResults.Ok(new PasskeyStatus(site.Matches(context.Request)));
        });
        group.MapPost("/options", StartLogin).AddEndpointFilter(GuardAsync);
        group.MapPost("/verify", VerifyLoginAsync).AddEndpointFilter(GuardAsync);
    }

    public static void MapPasskeyManagement(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/admins/passkeys");
        group.MapGet("", (HttpContext context, PasskeyRepository keys) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return context.IsDemo()
                ? Results.Forbid()
                : Results.Ok(keys.List(context.User.Identity!.Name!).Select(ToResponse).ToArray());
        });
        group.MapPost("/options", StartRegistration).AddEndpointFilter(GuardAsync);
        group.MapPost("/verify", VerifyRegistrationAsync).AddEndpointFilter(GuardAsync);
        group.MapDelete("/{id}", Delete).AddEndpointFilter(GuardAsync);
    }

    private static IResult StartLogin(HttpContext context, PasskeySite site, PasskeyAttempts attempts)
    {
        var options = site.Verifier!.GetAssertionOptions(new GetAssertionOptionsParams
        {
            UserVerification = UserVerificationRequirement.Required
        });
        var id = attempts.Start(context, (browser, expires) => new PasskeyAssertionAttempt(browser, expires, options));
        return id is null
            ? Busy(context)
            : Results.Ok(new PasskeyOptionsResponse(id,
                JsonSerializer.SerializeToElement(options, FidoModelSerializerContext.Default.AssertionOptions)));
    }

    private static async Task<IResult> VerifyLoginAsync(
        PasskeyVerificationRequest request, HttpContext context, PasskeySite site, PasskeyAttempts attempts,
        PasskeyRepository keys, EventLog events, CancellationToken cancellationToken)
    {
        if (attempts.Take<PasskeyAssertionAttempt>(context, request.AttemptId) is not { } attempt)
        {
            return InvalidAttempt();
        }

        try
        {
            var raw = request.Credential.ValueKind == JsonValueKind.Object
                ? request.Credential.Deserialize(FidoModelSerializerContext.Default.AuthenticatorAssertionRawResponse)
                : null;
            if (raw?.RawId is not { Length: > 0 } rawId
                || raw.Response?.UserHandle is not { Length: > 0 } handle
                || !IsSameOrigin(raw.Response.ClientDataJson, site.Address!))
            {
                return Results.Unauthorized();
            }

            var id = WebEncoders.Base64UrlEncode(rawId);
            if (keys.LoginKey(id, site.Address!) is not { } key || WebEncoders.Base64UrlEncode(handle) != key.UserHandle)
            {
                return Results.Unauthorized();
            }

            var result = await site.Verifier!.MakeAssertionAsync(new MakeAssertionParams
            {
                AssertionResponse = raw,
                OriginalOptions = attempt.Options,
                StoredPublicKey = key.PublicKey,
                StoredSignatureCounter = key.SignCount,
                IsUserHandleOwnerOfCredentialIdCallback = (candidate, _) => Task.FromResult(
                    candidate.CredentialId.AsSpan().SequenceEqual(rawId) && candidate.UserHandle.AsSpan().SequenceEqual(handle))
            }, cancellationToken);

            if (!keys.AcceptLogin(id, site.Address!, key, result.SignCount))
            {
                return Results.Unauthorized();
            }

            await AuthApi.SignInAsync(context, events, key.Username, passkey: true);
            return Results.Ok(new HealthResponse("ok"));
        }
        catch (Exception exception) when (IsInvalidWebAuthn(exception))
        {
            return Results.Unauthorized();
        }
    }

    private static IResult StartRegistration(
        PasskeyRegistrationRequest request, HttpContext context, PasskeySite site, PasskeyAttempts attempts,
        PasskeyRepository keys, LoginThrottle throttle, TimeProvider clock)
    {
        var name = request.Name?.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 80)
        {
            return Results.BadRequest(new ApiError("passkey_name_invalid", "Enter a passkey name up to 80 characters."));
        }

        var username = context.User.Identity!.Name!;
        if (VerifyPassword(context, keys, throttle, clock, username, request.CurrentPassword, out var owner) is { } refusal)
        {
            return refusal;
        }

        var handle = owner!.UserHandle is { } existing ? WebEncoders.Base64UrlDecode(existing) : RandomNumberGenerator.GetBytes(32);
        var options = site.Verifier!.RequestNewCredential(new RequestNewCredentialParams
        {
            User = new Fido2User { Id = handle, Name = owner.Username, DisplayName = owner.Username },
            AuthenticatorSelection = new AuthenticatorSelection
            {
                ResidentKey = ResidentKeyRequirement.Required,
                UserVerification = UserVerificationRequirement.Required
            },
            AttestationPreference = AttestationConveyancePreference.None,
            ExcludeCredentials = keys.List(owner.Username).Where(key => key.Origin == site.Address)
                .Select(key => new PublicKeyCredentialDescriptor(WebEncoders.Base64UrlDecode(key.CredentialId))).ToArray()
        });

        var id = attempts.Start(context,
            (browser, expires) => new PasskeyRegistrationAttempt(browser, expires, options, owner, name));
        return id is null
            ? Busy(context)
            : Results.Ok(new PasskeyOptionsResponse(id,
                JsonSerializer.SerializeToElement(options, FidoModelSerializerContext.Default.CredentialCreateOptions)));
    }

    private static async Task<IResult> VerifyRegistrationAsync(
        PasskeyVerificationRequest request, HttpContext context, PasskeySite site, PasskeyAttempts attempts,
        PasskeyRepository keys, EventLog events, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (attempts.Take<PasskeyRegistrationAttempt>(context, request.AttemptId) is not { } attempt
            || !string.Equals(attempt.Owner.Username, context.User.Identity!.Name, StringComparison.OrdinalIgnoreCase))
        {
            return InvalidAttempt();
        }

        try
        {
            var raw = request.Credential.ValueKind == JsonValueKind.Object
                ? request.Credential.Deserialize(ControlJsonContext.Default.AuthenticatorAttestationRawResponse)
                : null;
            if (raw?.RawId is not { Length: > 0 } || raw.Response is null
                || !IsSameOrigin(raw.Response.ClientDataJson, site.Address!))
            {
                return InvalidRegistration();
            }

            var result = await site.Verifier!.MakeNewCredentialAsync(new MakeNewCredentialParams
            {
                AttestationResponse = raw,
                OriginalOptions = attempt.Options,
                IsCredentialIdUniqueToUserCallback = (candidate, _) =>
                    Task.FromResult(!keys.Exists(WebEncoders.Base64UrlEncode(candidate.CredentialId)))
            }, cancellationToken);

            var key = new PanelPasskeyRow(WebEncoders.Base64UrlEncode(result.Id), result.PublicKey,
                site.Address!, attempt.Name, result.SignCount, clock.GetUtcNow());
            if (!keys.Add(attempt.Owner, WebEncoders.Base64UrlEncode(attempt.Options.User.Id), key))
            {
                return InvalidAttempt();
            }

            events.Record("admin.passkey_added", $"Admin {attempt.Owner.Username} added a passkey.", actor: attempt.Owner.Username);
            return Results.Created($"/api/admins/passkeys/{key.CredentialId}", ToResponse(key));
        }
        catch (Exception exception) when (IsInvalidWebAuthn(exception))
        {
            return InvalidRegistration();
        }
    }

    private static IResult Delete(
        string id, [FromBody] PasskeyPasswordRequest request, HttpContext context, PasskeyRepository keys,
        LoginThrottle throttle, EventLog events, TimeProvider clock)
    {
        var username = context.User.Identity!.Name!;
        if (VerifyPassword(context, keys, throttle, clock, username, request.CurrentPassword, out var owner) is { } refusal)
        {
            return refusal;
        }

        if (!keys.Delete(owner!, id))
        {
            return Results.NotFound(new ApiError("passkey_not_found", "The passkey could not be found or the account changed."));
        }

        events.Record("admin.passkey_removed", $"Admin {owner!.Username} removed a passkey.", actor: owner.Username);
        return Results.NoContent();
    }

    private static IResult? VerifyPassword(
        HttpContext context, PasskeyRepository keys, LoginThrottle throttle, TimeProvider clock,
        string username, string? password, out PasskeyOwner? owner)
    {
        owner = null;
        var now = clock.GetUtcNow();
        var address = context.SourceAddress();
        if (throttle.Check(username, address, now) is { Allowed: false } refusal)
        {
            return Busy(context, (int)Math.Ceiling(refusal.RetryAfter.TotalSeconds));
        }

        owner = keys.Owner(username);
        if (owner is null || password is null || !AdminAccounts.VerifyPassword(password, owner.PasswordHash))
        {
            throttle.RecordFailure(username, address, now);
            return Results.BadRequest(new ApiError("password_incorrect", "The current password is not right."));
        }

        throttle.RecordSuccess(username, address);
        return null;
    }

    private static ValueTask<object?> GuardAsync(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var context = invocation.HttpContext;
        context.Response.Headers.CacheControl = "no-store";
        if (!context.RequestServices.GetRequiredService<PasskeySite>().AllowsPost(context.Request))
        {
            return ValueTask.FromResult<object?>(Results.Forbid());
        }

        return context.RequestServices.GetRequiredService<PasskeyAttempts>().AllowRequest()
            ? next(invocation)
            : ValueTask.FromResult<object?>(Busy(context));
    }

    private static bool IsSameOrigin(byte[]? json, string origin)
    {
        if (json is null)
        {
            return false;
        }

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        return root.ValueKind == JsonValueKind.Object
               && root.TryGetProperty("origin", out var value) && value.ValueKind == JsonValueKind.String
               && string.Equals(value.GetString(), origin, StringComparison.Ordinal)
               && (!root.TryGetProperty("crossOrigin", out var crossOrigin) || crossOrigin.ValueKind == JsonValueKind.False);
    }

    private static bool IsInvalidWebAuthn(Exception exception)
        => exception is Fido2VerificationException or JsonException or FormatException;

    private static IResult InvalidAttempt() => Results.BadRequest(
        new ApiError("passkey_attempt_invalid", "The passkey request expired or changed. Start again."));

    private static IResult InvalidRegistration() => Results.BadRequest(
        new ApiError("passkey_registration_invalid", "The passkey could not be registered. Try again with a different key."));

    private static IResult Busy(HttpContext context, int retrySeconds = 60)
    {
        context.Response.Headers.RetryAfter = retrySeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Results.Json(new ApiError("passkey_throttled", "Too many requests. Wait and try again."),
            statusCode: StatusCodes.Status429TooManyRequests);
    }

    private static PasskeyResponse ToResponse(PanelPasskeyRow key) => new(key.CredentialId, key.Name, key.CreatedAt);
}

/// <summary>Whether the current panel address has passkey sign-in enabled.</summary>
internal sealed record PasskeyStatus(bool Enabled);

/// <summary>WebAuthn options and the ID used to complete this browser's request.</summary>
internal sealed record PasskeyOptionsResponse(string AttemptId, JsonElement Options);

/// <summary>The browser's WebAuthn credential response for a pending request.</summary>
internal sealed record PasskeyVerificationRequest(string? AttemptId, JsonElement Credential);

/// <summary>The proposed passkey label and the administrator's current password.</summary>
internal sealed record PasskeyRegistrationRequest(string? Name, string? CurrentPassword);

/// <summary>Password confirmation for revoking a passkey.</summary>
internal sealed record PasskeyPasswordRequest(string? CurrentPassword);

/// <summary>A passkey owned by the signed-in administrator.</summary>
internal sealed record PasskeyResponse(string Id, string Name, DateTimeOffset CreatedAt);
