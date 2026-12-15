#!/usr/bin/env dotnet
#:property PublishAot=false
#:property Nullable=enable
#:property ImplicitUsings=enable

// Renames the config model of the template packs next to this script.
//
//   dotnet run Rename-Config.cs -- Acme
//   dotnet run Rename-Config.cs -- Acme --company AcmeCorp --what-if
//
// The config Id appears in three places, and this script changes all of them:
//   - file names:   appsettings.<Env>.<Id>.json, appsettings.<Env>.<Id>.<Sts>.json, ...
//   - config.json:  "Id" and "Company"
//   - Deploy.txt:   the -c <Id> argument of arc4u.licmanager
//
// Run with --help for every option.

using System.Text;
using System.Text.RegularExpressions;

const string Usage = """
    Renames the config model of the template packs next to this script.

    Usage:
      dotnet run Rename-Config.cs -- [options] <NewId>

    Options:
      --from <OldId>      Current Id. Default: the Id read from config.json (required when it holds several configs).
      --company <Name>    Value for "Company". Default: <NewId>.
      --what-if           Show what would change, change nothing (alias: -n, --dry-run).
      --root <Folder>     Folder holding the packs and Deploy.txt. Default: the folder of this script.
      -h, --help          Show this help.
    """;

string? newId = null, from = null, company = null, root = null;
var whatIf = false;
try
{
    for (var i = 0; i < args.Length; i++)
    {
        string Value() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
        switch (args[i])
        {
            case "--from": from = Value(); break;
            case "--company": company = Value(); break;
            case "--root": root = Value(); break;
            case "--what-if" or "--dry-run" or "-n": whatIf = true; break;
            case "-h" or "--help" or "-?": Console.WriteLine(Usage); return 0;
            case var a when a.StartsWith('-'): throw new ArgumentException($"Unknown option: {a}");
            case var a: newId = newId is null ? a : throw new ArgumentException("Only one new Id expected."); break;
        }
    }
    if (newId is null) { Console.WriteLine(Usage); return 2; }
}
catch (ArgumentException e)
{
    Console.Error.WriteLine($"error: {e.Message}");
    Console.Error.WriteLine("Run with --help for the options.");
    return 2;
}

try
{
    return Run();
}
catch (RenameException e)
{
    Console.Error.WriteLine($"error: {e.Message}");
    return 1;
}

int Run()
{
    company ??= newId;

    // A dot would add a segment to the file names, which the generator splits on.
    var valid = new Regex("^[A-Za-z][A-Za-z0-9_]*$");
    if (!valid.IsMatch(newId)) throw new RenameException($"Invalid Id '{newId}': use letters, digits and _ only, starting with a letter.");
    if (!valid.IsMatch(company)) throw new RenameException($"Invalid company '{company}': use letters, digits and _ only, starting with a letter.");

    root = Path.GetFullPath(root
        ?? AppContext.GetData("EntryPointFileDirectoryPath") as string
        ?? Directory.GetCurrentDirectory());
    var packs = Directory.EnumerateDirectories(root)
        .Where(d => File.Exists(Path.Combine(d, "config.json")))
        .OrderBy(d => d, StringComparer.Ordinal)
        .ToList();
    if (packs.Count == 0) throw new RenameException($"No template pack (folder with a config.json) found in {root}.");

    string Rel(string path) => Path.GetRelativePath(root, path);

    // Find the current Id.
    if (from is null)
    {
        var ids = packs
            .SelectMany(p => Regex.Matches(TextFile.Read(Path.Combine(p, "config.json")).Text, "\"Id\"\\s*:\\s*\"([^\"]*)\"")
                .Select(m => m.Groups[1].Value))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        if (ids.Count != 1) throw new RenameException($"Found {ids.Count} config Ids ({string.Join(", ", ids)}); pass the one to rename with --from.");
        from = ids[0];
    }
    if (from == newId) throw new RenameException($"The config is already named '{newId}'.");

    Console.WriteLine($"Renaming config '{from}' to '{newId}' (Company: '{company}')");
    if (whatIf) Console.WriteLine("(what-if: nothing is changed)");
    var fromRx = Regex.Escape(from);

    foreach (var pack in packs)
    {
        Console.WriteLine($"Pack {Rel(pack)}:");

        // 1. File names: every file with a name segment equal to the old Id.
        var renamed = 0;
        foreach (var file in Directory.EnumerateFiles(pack, $"*.{from}.*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToList())
        {
            var name = Path.GetFileName(file);
            var newName = string.Join('.', name.Split('.').Select(s => s == from ? newId : s));
            if (newName == name) continue; // the search pattern ignores case, the segments do not
            var target = Path.Combine(Path.GetDirectoryName(file)!, newName);
            if (File.Exists(target) || Directory.Exists(target)) throw new RenameException($"{Rel(target)} already exists.");
            if (!whatIf) File.Move(file, target);
            Console.WriteLine($"  {Rel(file)} -> {newName}");
            renamed++;
        }
        Console.WriteLine($"  {renamed} file(s) {(whatIf ? "to rename" : "renamed")}");

        // 2. config.json: Id and Company of the renamed config only (Company follows Id in the same object).
        var cfg = Path.Combine(pack, "config.json");
        var content = TextFile.Read(cfg);
        var idMatch = Regex.Match(content.Text, $"(\"Id\"\\s*:\\s*\"){fromRx}\"");
        if (!idMatch.Success) throw new RenameException($"No config with Id '{from}' in {Rel(cfg)}.");
        var text = content.Text[..idMatch.Index] + idMatch.Groups[1].Value + newId + '"' + content.Text[(idMatch.Index + idMatch.Length)..];
        var after = idMatch.Index + idMatch.Groups[1].Length + newId.Length + 1;
        var nextId = Regex.Match(text[after..], "\"Id\"\\s*:");
        var end = nextId.Success ? after + nextId.Index : text.Length;
        var companyMatch = new Regex("(\"Company\"\\s*:\\s*\")[^\"]*\"").Match(text, after, end - after);
        if (companyMatch.Success)
            text = text[..companyMatch.Index] + companyMatch.Groups[1].Value + company + '"' + text[(companyMatch.Index + companyMatch.Length)..];
        Console.WriteLine($"  {Rel(cfg)}: Id and Company {(whatIf ? "to set" : "set")}");
        if (!whatIf) TextFile.Write(cfg, text, content.Bom);
    }

    // 3. Deploy.txt: the -c argument.
    var deploy = Path.Combine(root, "Deploy.txt");
    if (File.Exists(deploy))
    {
        var content = TextFile.Read(deploy);
        var text = Regex.Replace(content.Text, $@"(\s-c\s+){fromRx}(?=\s|$)", m => m.Groups[1].Value + newId);
        Console.WriteLine($"Deploy.txt: -c {newId} {(whatIf ? "to set" : "set")}");
        if (!whatIf) TextFile.Write(deploy, text, content.Bom);
    }

    // Anything left is worth a look: the old name may also be part of a host, a namespace or a comment.
    if (!whatIf)
    {
        var word = new Regex($@"\b{fromRx}\b");
        var self = new[] { "Rename-Config.cs" };
        var left = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(f => !self.Contains(Path.GetFileName(f)) && !Rel(f).Split(Path.DirectorySeparatorChar).Any(s => s.StartsWith('.')))
            .Where(f => TextFile.TryRead(f) is { } t && word.IsMatch(t))
            .Order(StringComparer.Ordinal)
            .ToList();
        if (left.Count > 0)
        {
            Console.WriteLine($"warning: '{from}' still appears in:");
            foreach (var f in left) Console.WriteLine($"  {Rel(f)}");
        }
    }
    Console.WriteLine("Done.");
    return 0;
}

// Reads and writes a text file as it is: keeps a BOM and the line endings.
record TextFile(string Text, bool Bom)
{
    public static TextFile Read(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        var skip = bom ? 3 : 0;
        return new TextFile(new UTF8Encoding(false).GetString(bytes, skip, bytes.Length - skip), bom);
    }

    public static void Write(string path, string text, bool bom) => File.WriteAllText(path, text, new UTF8Encoding(bom));

    // The text of a file, or null for a binary one (it holds a NUL byte, as grep -I judges).
    public static string? TryRead(string path)
    {
        var bytes = File.ReadAllBytes(path);
        return Array.IndexOf(bytes, (byte)0) >= 0 ? null : Read(path).Text;
    }
}

class RenameException(string message) : Exception(message);
