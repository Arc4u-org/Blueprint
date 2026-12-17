// Copyright (c) 2026 Gilles Flisch.
// Licensed under the MIT License. See LICENSE in the IDP-Registration folder.

using System.Text.RegularExpressions;

namespace Arc4u.IdpRegistration;

/// <summary>
/// The rules a <see cref="RegistrationResult"/> must meet before the CLI writes it into the hosts, on top of what the
/// JSON Schema describes: how each secret is protected, and, when the manifest is given, that the result answers it.
/// See the IDP-Registration README, section "Result".
/// </summary>
public static partial class RegistrationResultValidator
{
    /// <summary>The prefix of a value the Arc4u configuration decryptor decrypts.</summary>
    public const string DecryptPrefix = "Decrypt:";

    /// <summary>The only environment a <see cref="SecretProtection.Plain"/> secret is allowed in.</summary>
    public const string DevelopmentEnvironment = "Development";

    /// <summary>
    /// Every rule the result breaks, each prefixed with the JSON path of the value. Empty when the result is valid.
    /// </summary>
    /// <param name="result">The result to check.</param>
    /// <param name="manifest">
    /// The manifest the result answers, when available: the result must then be for the same solution and environment,
    /// list every client of the manifest, and give no secret to a public client.
    /// </param>
    public static IReadOnlyList<string> Validate(RegistrationResult result, RegistrationManifest? manifest = null)
    {
        ArgumentNullException.ThrowIfNull(result);

        var errors = new List<string>();

        if (result.Version != RegistrationResult.CurrentVersion)
        {
            errors.Add($"Version: {result.Version} is not supported; expected {RegistrationResult.CurrentVersion}.");
        }

        Required(errors, "Solution", result.Solution);
        Required(errors, "Environment", result.Environment);
        Required(errors, "Provider", result.Provider);
        if (!string.IsNullOrWhiteSpace(result.Provider) && !RegistrationFiles.IsValidProvider(result.Provider))
        {
            errors.Add($"Provider: '{result.Provider}' must start with a letter or digit and contain only letters, digits, '_' or '-': it is part of the result file name.");
        }

        if (!Uri.TryCreate(result.Authority?.Url, UriKind.Absolute, out var authority)
            || (authority.Scheme != Uri.UriSchemeHttps && !(authority.Scheme == Uri.UriSchemeHttp && authority.IsLoopback)))
        {
            errors.Add($"Authority.Url: '{result.Authority?.Url}' must be an absolute https URI (http only on a loopback address).");
        }

        if (result.OAuth2?.Audiences is not { Count: > 0 } || result.OAuth2.Audiences.Exists(string.IsNullOrWhiteSpace))
        {
            errors.Add("OAuth2.Audiences: at least one non-empty audience is required.");
        }

        foreach (var (key, client) in result.OpenIdConnect ?? [])
        {
            ValidateClient(errors, $"OpenIdConnect.{key}", client, result.Environment);
        }

        foreach (var (key, client) in result.ClientCredentials ?? [])
        {
            ValidateClient(errors, $"ClientCredentials.{key}", client, result.Environment);
        }

        if (manifest is not null)
        {
            ValidateAgainstManifest(errors, result, manifest);
        }

        return errors;
    }

    private static void ValidateClient(List<string> errors, string path, RegisteredClient? client, string environment)
    {
        if (client is null)
        {
            errors.Add($"{path}: must be an object.");
            return;
        }

        Required(errors, $"{path}.ClientId", client.ClientId);

        if (client.Secret is { } secret)
        {
            ValidateSecret(errors, $"{path}.Secret", secret, environment);
        }
    }

    private static void ValidateSecret(List<string> errors, string path, RegisteredSecret secret, string environment)
    {
        if (string.IsNullOrWhiteSpace(secret.Value))
        {
            errors.Add($"{path}.Value: is required.");
            return;
        }

        switch (secret.Protection)
        {
            case SecretProtection.Plain:
                if (!string.Equals(environment, DevelopmentEnvironment, StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add($"{path}.Protection: a Plain secret is only allowed in {DevelopmentEnvironment}; use Certificate or Reference for {environment}.");
                }

                break;

            case SecretProtection.Certificate:
                if (!secret.Value.StartsWith(DecryptPrefix, StringComparison.Ordinal) || secret.Value.Length == DecryptPrefix.Length)
                {
                    errors.Add($"{path}.Value: a Certificate secret is the '{DecryptPrefix}...' value the Arc4u configuration decryptor reads.");
                }

                break;

            case SecretProtection.Reference:
                if (!Uri.TryCreate(secret.Value, UriKind.Absolute, out var reference)
                    || !secret.Value.StartsWith(reference.Scheme + ":", StringComparison.OrdinalIgnoreCase)
                    || reference.IsFile)
                {
                    errors.Add($"{path}.Value: a Reference secret is the absolute URI of the secret in a vault.");
                }

                break;

            default:
                errors.Add($"{path}.Protection: {secret.Protection} is not a known protection.");
                break;
        }

        if (secret.CertificateThumbprint is not null)
        {
            if (secret.Protection != SecretProtection.Certificate)
            {
                errors.Add($"{path}.CertificateThumbprint: only for a Certificate secret.");
            }
            else if (!Thumbprint().IsMatch(secret.CertificateThumbprint))
            {
                errors.Add($"{path}.CertificateThumbprint: '{secret.CertificateThumbprint}' must be a SHA-1 (40) or SHA-256 (64) hexadecimal thumbprint.");
            }
        }

        if (secret is { CreatedAt: { } created, ExpiresAt: { } expires } && expires <= created)
        {
            errors.Add($"{path}.ExpiresAt: must be after CreatedAt.");
        }
    }

    private static void ValidateAgainstManifest(List<string> errors, RegistrationResult result, RegistrationManifest manifest)
    {
        if (!string.Equals(result.Solution, manifest.Solution, StringComparison.Ordinal))
        {
            errors.Add($"Solution: '{result.Solution}' does not answer the manifest of '{manifest.Solution}'.");
        }

        if (!string.Equals(result.Environment, manifest.Environment, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"Environment: '{result.Environment}' does not answer the manifest of '{manifest.Environment}'.");
        }

        foreach (var (key, client) in manifest.OpenIdConnect ?? [])
        {
            if (result.OpenIdConnect?.TryGetValue(key, out var registered) != true)
            {
                errors.Add($"OpenIdConnect.{key}: the manifest client is missing from the result.");
            }
            else if (client?.Kind is OpenIdConnectKind.Spa or OpenIdConnectKind.Native && registered!.Secret is not null)
            {
                errors.Add($"OpenIdConnect.{key}.Secret: a {client.Kind} application is a public client and has no secret.");
            }
        }

        foreach (var key in manifest.ClientCredentials?.Keys ?? Enumerable.Empty<string>())
        {
            if (result.ClientCredentials?.ContainsKey(key) != true)
            {
                errors.Add($"ClientCredentials.{key}: the manifest service account is missing from the result.");
            }
        }
    }

    private static void Required(List<string> errors, string path, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            errors.Add($"{path}: is required.");
        }
    }

    [GeneratedRegex("^([0-9A-Fa-f]{40}|[0-9A-Fa-f]{64})$")]
    private static partial Regex Thumbprint();
}
