// Copyright (c) 2026 Gilles Flisch.
// Licensed under the MIT License. See LICENSE in the IDP-Registration folder.

using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace Arc4u.IdpRegistration;

/// <summary>
/// The rules a <see cref="RegistrationManifest"/> must meet before a registration tool applies it, on top of what the
/// JSON Schema describes: references between sections, and redirect URIs that fit the kind of application.
/// See the IDP-Registration README, section "Validation rules".
/// </summary>
public static partial class RegistrationManifestValidator
{
    /// <summary>
    /// Every rule the manifest breaks, each prefixed with the JSON path of the value, e.g.
    /// <c>OpenIdConnect.gtw.Scopes[0]: 'read' is not a scope of OAuth2.Scopes.</c>. Empty when the manifest is valid.
    /// </summary>
    public static IReadOnlyList<string> Validate(RegistrationManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        var errors = new List<string>();

        if (manifest.Version != RegistrationManifest.CurrentVersion)
        {
            errors.Add($"Version: {manifest.Version} is not supported; expected {RegistrationManifest.CurrentVersion}.");
        }

        Required(errors, "Solution", manifest.Solution);
        Required(errors, "Environment", manifest.Environment);

        var scopes = ValidateApi(errors, manifest.OAuth2);
        var roles = manifest.OAuth2 is null ? [] : Names(manifest.OAuth2.Roles);

        ValidateKeys(errors, "OpenIdConnect", manifest.OpenIdConnect?.Keys);
        foreach (var (key, client) in manifest.OpenIdConnect ?? [])
        {
            ValidateOpenIdConnect(errors, $"OpenIdConnect.{key}", client, scopes);
        }

        ValidateKeys(errors, "ClientCredentials", manifest.ClientCredentials?.Keys);
        foreach (var (key, client) in manifest.ClientCredentials ?? [])
        {
            ValidateClientCredentials(errors, $"ClientCredentials.{key}", client, roles);
        }

        return errors;
    }

    private static HashSet<string> ValidateApi(List<string> errors, OAuth2Api? api)
    {
        if (api is null)
        {
            errors.Add("OAuth2: is required.");
            return [];
        }

        if (api.Audiences is not { Count: > 0 })
        {
            errors.Add("OAuth2.Audiences: at least one audience is required.");
        }
        else
        {
            for (var i = 0; i < api.Audiences.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(api.Audiences[i]) || api.Audiences[i].Any(char.IsWhiteSpace))
                {
                    errors.Add($"OAuth2.Audiences[{i}]: must be a non-empty value without spaces.");
                }
            }

            Duplicates(errors, "OAuth2.Audiences", api.Audiences, StringComparer.Ordinal);
        }

        ValidatePermissions(errors, "OAuth2.Scopes", api.Scopes);
        ValidatePermissions(errors, "OAuth2.Roles", api.Roles);

        return Names(api.Scopes);
    }

    private static void ValidatePermissions(List<string> errors, string path, List<ApiPermissionDefinition>? permissions)
    {
        if (permissions is null)
        {
            return;
        }

        for (var i = 0; i < permissions.Count; i++)
        {
            if (!PermissionName().IsMatch(permissions[i]?.Name ?? string.Empty))
            {
                errors.Add($"{path}[{i}].Name: '{permissions[i]?.Name}' must start with a letter or digit and contain only letters, digits, '.', '_', ':' or '-'.");
            }
        }

        Duplicates(errors, path, permissions.Select(p => p?.Name ?? string.Empty), StringComparer.Ordinal);
    }

    private static void ValidateOpenIdConnect(List<string> errors, string path, OpenIdConnectClient? client, HashSet<string> scopes)
    {
        if (client is null)
        {
            errors.Add($"{path}: must be an object.");
            return;
        }

        Required(errors, $"{path}.DisplayName", client.DisplayName);

        if (client.RedirectUris is not { Count: > 0 })
        {
            errors.Add($"{path}.RedirectUris: at least one redirect URI is required.");
        }
        else
        {
            for (var i = 0; i < client.RedirectUris.Count; i++)
            {
                var error = RedirectUriError(client.Kind, client.RedirectUris[i]);
                if (error is not null)
                {
                    errors.Add($"{path}.RedirectUris[{i}]: {error}");
                }
            }

            Duplicates(errors, $"{path}.RedirectUris", client.RedirectUris, StringComparer.Ordinal);
        }

        for (var i = 0; i < (client.PostLogoutRedirectUris?.Count ?? 0); i++)
        {
            var error = RedirectUriError(client.Kind, client.PostLogoutRedirectUris![i]);
            if (error is not null)
            {
                errors.Add($"{path}.PostLogoutRedirectUris[{i}]: {error}");
            }
        }

        References(errors, $"{path}.Scopes", client.Scopes, scopes, "a scope of OAuth2.Scopes");

        if (client.Kind is OpenIdConnectKind.Spa or OpenIdConnectKind.Native && client.Secret is not null)
        {
            errors.Add($"{path}.Secret: a {client.Kind} application is a public client and has no secret.");
        }

        ValidateSecret(errors, $"{path}.Secret", client.Secret);
    }

    private static void ValidateClientCredentials(List<string> errors, string path, ClientCredentialsClient? client, HashSet<string> roles)
    {
        if (client is null)
        {
            errors.Add($"{path}: must be an object.");
            return;
        }

        Required(errors, $"{path}.DisplayName", client.DisplayName);

        if (client.Roles is not { Count: > 0 })
        {
            errors.Add($"{path}.Roles: at least one role is required.");
        }

        References(errors, $"{path}.Roles", client.Roles, roles, "a role of OAuth2.Roles");
        ValidateSecret(errors, $"{path}.Secret", client.Secret);
    }

    private static void ValidateSecret(List<string> errors, string path, SecretDestination? secret)
    {
        if (secret is null)
        {
            return;
        }

        if (!Enum.IsDefined(secret.Store))
        {
            errors.Add($"{path}.Store: {secret.Store} is not a known store.");
        }
        else if (secret.Store != SecretStore.Display && !ConfigurationKey().IsMatch(secret.Key ?? string.Empty))
        {
            errors.Add($"{path}.Key: '{secret.Key}' must be a configuration key such as 'Authentication:OpenId.Settings:ClientSecret' when Store is {secret.Store}.");
        }
    }

    /// <summary>
    /// Web and Spa: an absolute https URI, or http on a loopback host (local development). Native: a custom scheme
    /// (<c>mysol://callback</c>) or http on a loopback host (RFC 8252). A fragment is never allowed.
    /// </summary>
    private static string? RedirectUriError(OpenIdConnectKind kind, string? value)
    {
        // A rooted path such as "/signin-oidc" parses as an absolute file URI on Unix: the scheme must be written.
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || !value!.StartsWith(uri.Scheme + ":", StringComparison.OrdinalIgnoreCase)
            || uri.IsFile)
        {
            return $"'{value}' is not an absolute URI.";
        }

        if (!string.IsNullOrEmpty(uri.Fragment))
        {
            return $"'{value}' must not contain a fragment.";
        }

        var isHttps = uri.Scheme == Uri.UriSchemeHttps;
        var isLoopbackHttp = uri.Scheme == Uri.UriSchemeHttp && IsLoopback(uri);

        return kind switch
        {
            OpenIdConnectKind.Native when isHttps
                => $"'{value}': a Native application uses a custom scheme or http on a loopback address, not https.",
            OpenIdConnectKind.Native when uri.Scheme == Uri.UriSchemeHttp && !isLoopbackHttp
                => $"'{value}': http is only allowed on a loopback address.",
            OpenIdConnectKind.Native => null,
            _ when isHttps || isLoopbackHttp => null,
            _ => string.Create(CultureInfo.InvariantCulture,
                $"'{value}': a {kind} application uses https (http only on a loopback address)."),
        };
    }

    private static bool IsLoopback(Uri uri)
        => uri.IsLoopback
           || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)
           || (IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address));

    private static void ValidateKeys(List<string> errors, string path, IEnumerable<string>? keys)
    {
        if (keys is null)
        {
            return;
        }

        var list = keys.ToList();
        foreach (var key in list.Where(k => !Key().IsMatch(k)))
        {
            errors.Add($"{path}.{key}: the key must start with a letter or digit and contain only letters, digits, '.', '_' or '-'.");
        }

        // The keys become IDP object names, and most IDPs compare those ignoring case.
        Duplicates(errors, path, list, StringComparer.OrdinalIgnoreCase, "key");
    }

    private static void References(List<string> errors, string path, List<string>? values, HashSet<string> known, string what)
    {
        if (values is null)
        {
            return;
        }

        for (var i = 0; i < values.Count; i++)
        {
            if (!known.Contains(values[i] ?? string.Empty))
            {
                errors.Add($"{path}[{i}]: '{values[i]}' is not {what}.");
            }
        }

        Duplicates(errors, path, values, StringComparer.Ordinal);
    }

    private static void Duplicates(List<string> errors, string path, IEnumerable<string> values, StringComparer comparer, string what = "value")
    {
        foreach (var group in values.GroupBy(v => v, comparer).Where(g => g.Count() > 1))
        {
            errors.Add($"{path}: the {what} '{group.Key}' appears more than once.");
        }
    }

    private static void Required(List<string> errors, string path, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            errors.Add($"{path}: is required.");
        }
    }

    private static HashSet<string> Names(List<ApiPermissionDefinition>? permissions)
        => permissions is null ? [] : [.. permissions.Where(p => p is not null).Select(p => p.Name)];

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]*$")]
    private static partial Regex Key();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._:-]*$")]
    private static partial Regex PermissionName();

    [GeneratedRegex("^[A-Za-z0-9_.-]+(:[A-Za-z0-9_.-]+)*$")]
    private static partial Regex ConfigurationKey();
}
