// Copyright (c) 2026 Gilles Flisch.
// Licensed under the MIT License. See LICENSE in the IDP-Registration folder.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Arc4u.IdpRegistration;

/// <summary>
/// Source-generated (Native AOT safe) serialization of the registration files. Property names are written as the
/// C# names (PascalCase) and read ignoring case; comments and trailing commas are accepted in hand-edited files.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(RegistrationManifest))]
[JsonSerializable(typeof(RegistrationResult))]
public sealed partial class RegistrationJsonContext : JsonSerializerContext
{
}

/// <summary>Reads and writes the registration files.</summary>
public static class RegistrationJson
{
    /// <summary>Reads a manifest. Throws <see cref="JsonException"/> when the text is not a manifest; does not validate it.</summary>
    public static RegistrationManifest ReadManifest(string json)
        => JsonSerializer.Deserialize(json, RegistrationJsonContext.Default.RegistrationManifest)
           ?? throw new JsonException("The registration manifest is empty.");

    /// <summary>Writes a manifest, indented.</summary>
    public static string WriteManifest(RegistrationManifest manifest)
        => JsonSerializer.Serialize(manifest, RegistrationJsonContext.Default.RegistrationManifest);

    /// <summary>Reads a result. Throws <see cref="JsonException"/> when the text is not a result.</summary>
    public static RegistrationResult ReadResult(string json)
        => JsonSerializer.Deserialize(json, RegistrationJsonContext.Default.RegistrationResult)
           ?? throw new JsonException("The registration result is empty.");

    /// <summary>Writes a result, indented.</summary>
    public static string WriteResult(RegistrationResult result)
        => JsonSerializer.Serialize(result, RegistrationJsonContext.Default.RegistrationResult);

    /// <summary>Reads a manifest file.</summary>
    public static async Task<RegistrationManifest> LoadManifestAsync(string path, CancellationToken ct = default)
        => ReadManifest(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false));

    /// <summary>Writes a manifest file, creating its folder.</summary>
    public static Task SaveManifestAsync(string path, RegistrationManifest manifest, CancellationToken ct = default)
        => SaveAsync(path, WriteManifest(manifest), ct);

    /// <summary>Reads a result file.</summary>
    public static async Task<RegistrationResult> LoadResultAsync(string path, CancellationToken ct = default)
        => ReadResult(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false));

    /// <summary>Writes a result file, creating its folder.</summary>
    public static Task SaveResultAsync(string path, RegistrationResult result, CancellationToken ct = default)
        => SaveAsync(path, WriteResult(result), ct);

    private static Task SaveAsync(string path, string content, CancellationToken ct)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(folder))
        {
            Directory.CreateDirectory(folder);
        }

        return File.WriteAllTextAsync(path, content + "\n", ct);
    }
}

/// <summary>The names of the registration files in a generated solution.</summary>
public static class RegistrationFiles
{
    /// <summary>The solution folder holding the registration files.</summary>
    public const string Folder = "OAuth2";

    /// <summary><c>&lt;Solution&gt;.&lt;Environment&gt;.registration.json</c></summary>
    public static string ManifestFileName(string solution, string environment)
        => $"{solution}.{environment}.registration.json";

    /// <summary><c>&lt;Solution&gt;.&lt;Environment&gt;.registration.result.json</c></summary>
    public static string ResultFileName(string solution, string environment)
        => $"{solution}.{environment}.registration.result.json";
}

/// <summary>The JSON Schemas (draft 2020-12) of the registration files, embedded in the assembly.</summary>
public static class RegistrationSchemas
{
    /// <summary>
    /// The public address of the manifest schema version 1: its <c>$id</c>, and the <c>$schema</c> a manifest gives so
    /// editors validate it.
    /// </summary>
    public const string ManifestV1Url =
        "https://raw.githubusercontent.com/Arc4u-org/Blueprint/refs/heads/release/2026.1/IDP-Registration/schemas/registration/v1.json";

    /// <summary>The public address of the result schema version 1: its <c>$id</c>, and the <c>$schema</c> a result gives.</summary>
    public const string ResultV1Url =
        "https://raw.githubusercontent.com/Arc4u-org/Blueprint/refs/heads/release/2026.1/IDP-Registration/schemas/registration-result/v1.json";

    /// <summary>The schema of <see cref="RegistrationManifest"/> version 1.</summary>
    public static string ManifestV1 => Read("Arc4u.IdpRegistration.registration.v1.schema.json");

    /// <summary>The schema of <see cref="RegistrationResult"/> version 1.</summary>
    public static string ResultV1 => Read("Arc4u.IdpRegistration.registration-result.v1.schema.json");

    private static string Read(string name)
    {
        using var stream = typeof(RegistrationSchemas).Assembly.GetManifestResourceStream(name)
                           ?? throw new InvalidOperationException($"The embedded schema '{name}' is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
