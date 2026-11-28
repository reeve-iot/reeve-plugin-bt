#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Build.Framework;

public sealed class ReeveWriteThirdPartyNotices : Microsoft.Build.Utilities.Task
{
    private static readonly Regex NoticeFileName = new(
        @"^(licen[cs]e|copying|notice|third-?party-?notices?|thirdpartynotices)([.-][a-z0-9.-]*)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex LicenceFileName = new(@"^(licen[cs]e|copying)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> SpdxOperators = new(StringComparer.OrdinalIgnoreCase) { "AND", "OR", "WITH" };

    private const string Windows1252High = "\u20AC\u0081\u201A\u0192\u201E\u2026\u2020\u2021\u02C6\u2030\u0160\u2039\u0152\u008D\u017D\u008F\u0090\u2018\u2019\u201C\u201D\u2022\u2013\u2014\u02DC\u2122\u0161\u203A\u0153\u009D\u017E\u0178";

    [Required]
    public ITaskItem[] Files { get; set; } = Array.Empty<ITaskItem>();

    public ITaskItem[] Works { get; set; } = Array.Empty<ITaskItem>();

    public ITaskItem[] PackageLicences { get; set; } = Array.Empty<ITaskItem>();

    public string[] PackageRoots { get; set; } = Array.Empty<string>();

    public string[] ExcludedPackagePrefixes { get; set; } = Array.Empty<string>();

    public string[] LicencesNeedingCopyright { get; set; } = Array.Empty<string>();

    [Required]
    public string LicenseTextDirectory { get; set; } = "";

    [Required]
    public string Artefact { get; set; } = "";

    [Required]
    public string OutputFile { get; set; } = "";

    public override bool Execute()
    {
        var packages = CollectPackages();
        var texts = new Dictionary<string, LicenceText>(StringComparer.Ordinal);
        var rows = new List<string>();
        foreach (var package in packages.Values.OrderBy(p => p.Id, StringComparer.OrdinalIgnoreCase))
        {
            var row = DescribePackage(package, texts);
            if (row != null)
            {
                rows.Add(row);
            }
        }

        var shippedVersions = packages.Values
            .GroupBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(p => p.Version).ToList(), StringComparer.OrdinalIgnoreCase);
        var workRows = new List<string>();
        foreach (var work in Works.OrderBy(w => w.ItemSpec, StringComparer.OrdinalIgnoreCase))
        {
            var row = DescribeWork(work, shippedVersions, texts);
            if (row != null)
            {
                workRows.Add(row);
            }
        }

        if (Log.HasLoggedErrors)
        {
            return false;
        }

        WriteIfChanged(Render(rows, workRows, texts.Values));
        return true;
    }

    private Dictionary<string, Package> CollectPackages()
    {
        var packages = new Dictionary<string, Package>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Files)
        {
            var id = file.GetMetadata("NuGetPackageId");
            var version = file.GetMetadata("NuGetPackageVersion");
            if (id.Length == 0 || version.Length == 0)
            {
                continue;
            }

            if (ExcludedPackagePrefixes.Any(prefix => id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var key = id + "/" + version;
            if (!packages.TryGetValue(key, out var package))
            {
                package = new Package(id, version);
                packages.Add(key, package);
            }

            var declaredDirectory = file.GetMetadata("PackageDirectory");
            package.Directory ??= declaredDirectory.Length > 0 && Directory.Exists(declaredDirectory)
                ? declaredDirectory
                : PackageDirectoryFromPath(file.GetMetadata("FullPath"), id, version);
        }

        foreach (var package in packages.Values.Where(p => p.Directory == null))
        {
            package.Directory = PackageRoots
                .Select(root => new[]
                {
                    Path.Combine(root, package.Id.ToLowerInvariant(), package.Version.ToLowerInvariant()),
                    Path.Combine(root, package.Id, package.Version),
                })
                .SelectMany(candidates => candidates)
                .FirstOrDefault(Directory.Exists);
        }

        return packages;
    }

    private static string? PackageDirectoryFromPath(string fullPath, string id, string version)
    {
        var directory = fullPath.Length == 0 ? null : new FileInfo(fullPath).Directory;
        while (directory?.Parent != null)
        {
            if (string.Equals(directory.Name, version, StringComparison.OrdinalIgnoreCase)
                && string.Equals(directory.Parent.Name, id, StringComparison.OrdinalIgnoreCase))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        return null;
    }

    private string? DescribePackage(Package package, Dictionary<string, LicenceText> texts)
    {
        var label = $"`{package.Id}` {package.Version}";
        if (package.Directory == null)
        {
            Log.LogError(null, "REEVE0010", null, null, 0, 0, 0, 0,
                "Third-party notices: the directory of package {0} {1} was not found under its shipped files or under {2}, so its licence cannot be read.",
                package.Id, package.Version, string.Join(", ", PackageRoots));
            return null;
        }

        var nuspec = Directory.EnumerateFiles(package.Directory, "*.nuspec").FirstOrDefault();
        var metadata = nuspec == null ? null : XDocument.Load(nuspec).Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "metadata");
        string Value(string name) => metadata?.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim() ?? "";
        var licenceElement = metadata?.Elements().FirstOrDefault(e => e.Name.LocalName == "license");
        var licenceType = licenceElement?.Attribute("type")?.Value ?? "";
        var supplement = PackageLicences.FirstOrDefault(l => string.Equals(l.ItemSpec, package.Id, StringComparison.OrdinalIgnoreCase));
        var expression = licenceType == "expression" ? licenceElement!.Value.Trim() : supplement?.GetMetadata("License") ?? "";

        var files = new List<string>();
        if (licenceType == "file")
        {
            files.Add(Path.Combine(package.Directory, licenceElement!.Value.Trim().Replace('\\', Path.DirectorySeparatorChar)));
        }

        var suppliedFiles = FileList(supplement?.GetMetadata("LicenseFile") ?? "");
        files.AddRange(suppliedFiles);

        files.AddRange(Directory.EnumerateFiles(package.Directory)
            .Where(f => NoticeFileName.IsMatch(Path.GetFileName(f)))
            .Where(f => !files.Contains(f, StringComparer.Ordinal))
            .OrderBy(f => f, StringComparer.Ordinal));

        foreach (var file in files)
        {
            if (!File.Exists(file))
            {
                Log.LogError(null, "REEVE0010", null, null, 0, 0, 0, 0,
                    "Third-party notices: the licence file '{2}' of package {0} {1} does not exist.",
                    package.Id, package.Version, file);
                return null;
            }

            AddText(texts, $"{label}: {Path.GetFileName(file)}", ReadNotice(file), label);
        }

        var carriesLicence = licenceType == "file" || suppliedFiles.Count > 0 || files.Any(f => LicenceFileName.IsMatch(Path.GetFileName(f)));
        var copyright = FirstNonEmpty(supplement?.GetMetadata("Copyright") ?? "", Value("copyright"));
        if (!carriesLicence && !AddSpdxTexts(texts, expression, label, package.Id + " " + package.Version, copyright))
        {
            return null;
        }

        var licence = expression.Length > 0 ? expression : (files.Count > 0 ? "see licence text" : "");
        var source = FirstNonEmpty(Value("projectUrl"), metadata?.Elements().FirstOrDefault(e => e.Name.LocalName == "repository")?.Attribute("url")?.Value ?? "");
        return $"| {Cell(package.Id)} | {Cell(package.Version)} | {Cell(licence)} | {Cell(copyright)} | {Cell(source)} |";
    }

    private string? DescribeWork(ITaskItem work, Dictionary<string, List<string>> shippedVersions, Dictionary<string, LicenceText> texts)
    {
        var container = work.GetMetadata("InPackage");
        if (container.Length > 0 && !shippedVersions.ContainsKey(container))
        {
            return null;
        }

        var reviewedVersion = work.GetMetadata("InPackageVersion");
        if (reviewedVersion.Length > 0)
        {
            var shipped = shippedVersions[container].Where(v => !string.Equals(v, reviewedVersion, StringComparison.OrdinalIgnoreCase)).ToList();
            if (shipped.Count > 0)
            {
                Log.LogError(null, "REEVE0010", null, null, 0, 0, 0, 0,
                    "Third-party notices: the work '{0}' was reviewed inside {1} {2}, but this build ships {1} {3}. Review what that version carries, update the work's files and set its InPackageVersion to {3}.",
                    work.ItemSpec, container, reviewedVersion, string.Join(", ", shipped));
                return null;
            }
        }

        var label = $"{work.ItemSpec} {work.GetMetadata("Version")}".Trim();
        var licence = work.GetMetadata("License");
        if (licence.Length == 0)
        {
            Log.LogError(null, "REEVE0010", null, null, 0, 0, 0, 0,
                "Third-party notices: the work '{0}' declares no License.", work.ItemSpec);
            return null;
        }

        var licenceFiles = FileList(work.GetMetadata("LicenseFile"));
        foreach (var licenceFile in licenceFiles)
        {
            if (!File.Exists(licenceFile))
            {
                Log.LogError(null, "REEVE0010", null, null, 0, 0, 0, 0,
                    "Third-party notices: the licence file '{0}' of the work '{1}' does not exist.", licenceFile, work.ItemSpec);
                return null;
            }

            AddText(texts, $"{label}: {Path.GetFileName(licenceFile)}", ReadNotice(licenceFile), label);
        }

        if (licenceFiles.Count == 0 && !AddSpdxTexts(texts, licence, label, work.ItemSpec, work.GetMetadata("Copyright")))
        {
            return null;
        }

        var where = container.Length > 0 ? $"inside `{container}`" : work.GetMetadata("ShippedAs");
        return $"| {Cell(work.ItemSpec)} | {Cell(work.GetMetadata("Version"))} | {Cell(licence)} | {Cell(work.GetMetadata("Copyright"))} | {Cell(where)} | {Cell(work.GetMetadata("Source"))} |";
    }

    private bool AddSpdxTexts(Dictionary<string, LicenceText> texts, string expression, string label, string subject, string copyright)
    {
        var tokens = expression.Split(new[] { ' ', '(', ')' }, StringSplitOptions.RemoveEmptyEntries);
        var ids = tokens
            .Where((token, index) => !SpdxOperators.Contains(token) && (index == 0 || !string.Equals(tokens[index - 1], "WITH", StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (ids.Count == 0)
        {
            Log.LogError(null, "REEVE0010", null, null, 0, 0, 0, 0,
                "Third-party notices: {0} ships no licence file and states no SPDX licence expression. Give it a ReeveThirdPartyPackageLicence item in tools/third-party-notices/ThirdPartyNotices.targets.",
                subject);
            return false;
        }

        var complete = true;
        foreach (var id in ids)
        {
            if (copyright.Length == 0 && LicencesNeedingCopyright.Contains(id, StringComparer.OrdinalIgnoreCase))
            {
                Log.LogError(null, "REEVE0010", null, null, 0, 0, 0, 0,
                    "Third-party notices: {0} is licensed '{1}' and ships no licence file, and states no copyright notice, which '{2}' requires the notices to carry. Give it a Copyright on a ReeveThirdPartyPackageLicence item in tools/third-party-notices/ThirdPartyNotices.targets.",
                    subject, expression, id);
                complete = false;
                continue;
            }

            var path = Path.Combine(LicenseTextDirectory, id + ".txt");
            if (!File.Exists(path))
            {
                Log.LogError(null, "REEVE0010", null, null, 0, 0, 0, 0,
                    "Third-party notices: {0} is licensed '{1}' and ships no licence file, and {2} has no text for '{3}'. Add the SPDX text as {3}.txt there.",
                    subject, expression, LicenseTextDirectory, id);
                complete = false;
                continue;
            }

            AddText(texts, id, File.ReadAllText(path), label, template: true);
        }

        return complete;
    }

    private static List<string> FileList(string value) =>
        value.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries).Select(f => f.Trim()).Where(f => f.Length > 0).ToList();

    private static string ReadNotice(string path)
    {
        var content = File.ReadAllText(path);
        return string.Equals(Path.GetExtension(path), ".rtf", StringComparison.OrdinalIgnoreCase) ? RtfToText(content) : content;
    }

    private static string RtfToText(string rtf)
    {
        var text = new StringBuilder();
        var outer = new Stack<(bool Skipping, int FallbackLength)>();
        var skipping = false;
        var fallbackLength = 1;
        var i = 0;
        while (i < rtf.Length)
        {
            var c = rtf[i];
            if (c == '{')
            {
                outer.Push((skipping, fallbackLength));
                i++;
            }
            else if (c == '}')
            {
                (skipping, fallbackLength) = outer.Count > 0 ? outer.Pop() : (false, 1);
                i++;
            }
            else if (c == '\\' && i + 1 < rtf.Length)
            {
                i = ReadControl(rtf, i + 1, text, ref skipping, ref fallbackLength);
            }
            else
            {
                if (!skipping && c != '\r' && c != '\n')
                {
                    text.Append(c);
                }

                i++;
            }
        }

        return Regex.Replace(text.ToString(), @"[ \t\u00A0]+\n", "\n").Trim();
    }

    private static int ReadControl(string rtf, int i, StringBuilder text, ref bool skipping, ref int fallbackLength)
    {
        var c = rtf[i];
        if (c == '\\' || c == '{' || c == '}')
        {
            if (!skipping)
            {
                text.Append(c);
            }

            return i + 1;
        }

        if (c == '\'' && i + 2 < rtf.Length)
        {
            var code = Convert.ToInt32(rtf.Substring(i + 1, 2), 16);
            if (!skipping)
            {
                text.Append(code is >= 0x80 and < 0xA0 ? Windows1252High[code - 0x80] : (char)code);
            }

            return i + 3;
        }

        if (c == '*')
        {
            skipping = true;
            return i + 1;
        }

        if (c == '\r' || c == '\n')
        {
            if (!skipping)
            {
                text.Append('\n');
            }

            return i + 1;
        }

        if (!char.IsLetter(c))
        {
            if (!skipping && c == '~')
            {
                text.Append(' ');
            }

            return i + 1;
        }

        i = ReadControlWord(rtf, i, out var word, out var number);
        switch (word)
        {
            case "par":
            case "line":
                if (!skipping)
                {
                    text.Append('\n');
                }

                break;
            case "tab":
                if (!skipping)
                {
                    text.Append('\t');
                }

                break;
            case "u":
                if (!skipping && int.TryParse(number, out var unicode))
                {
                    text.Append((char)(unicode < 0 ? unicode + 65536 : unicode));
                }

                i = SkipFallback(rtf, i, fallbackLength);
                break;
            case "uc":
                if (int.TryParse(number, out var length) && length >= 0)
                {
                    fallbackLength = length;
                }

                break;
            case "fonttbl":
            case "colortbl":
            case "stylesheet":
            case "info":
            case "pict":
                skipping = true;
                break;
        }

        return i;
    }

    private static int ReadControlWord(string rtf, int i, out string word, out string number)
    {
        var start = i;
        while (i < rtf.Length && char.IsLetter(rtf[i]))
        {
            i++;
        }

        word = rtf.Substring(start, i - start);
        var numberStart = i;
        if (i < rtf.Length && rtf[i] == '-')
        {
            i++;
        }

        while (i < rtf.Length && char.IsDigit(rtf[i]))
        {
            i++;
        }

        number = rtf.Substring(numberStart, i - numberStart);
        if (i < rtf.Length && rtf[i] == ' ')
        {
            i++;
        }

        return i;
    }

    private static int SkipFallback(string rtf, int i, int length)
    {
        while (length > 0 && i < rtf.Length && rtf[i] != '{' && rtf[i] != '}')
        {
            if (rtf[i] == '\r' || rtf[i] == '\n')
            {
                i++;
                continue;
            }

            if (rtf[i] != '\\' || i + 1 >= rtf.Length)
            {
                i++;
            }
            else if (rtf[i + 1] == '\'')
            {
                i = Math.Min(rtf.Length, i + 4);
            }
            else if (char.IsLetter(rtf[i + 1]))
            {
                i = ReadControlWord(rtf, i + 1, out _, out _);
            }
            else
            {
                i += 2;
            }

            length--;
        }

        return i;
    }

    private static void AddText(Dictionary<string, LicenceText> texts, string title, string content, string user, bool template = false)
    {
        var normalised = content.Replace("\r\n", "\n").Replace('\r', '\n').Trim('\n', ' ', '\t', '\uFEFF');
        string key;
        using (var sha = SHA256.Create())
        {
            key = Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(normalised)));
        }

        if (!texts.TryGetValue(key, out var text))
        {
            text = new LicenceText(title, normalised, template);
            texts.Add(key, text);
        }

        text.Users.Add(user);
    }

    private string Render(List<string> rows, List<string> workRows, IEnumerable<LicenceText> texts)
    {
        var builder = new StringBuilder();
        builder.Append("# Third-party notices: ").Append(Artefact).Append("\n\n");
        builder.Append("The build generates this file from the third-party packages of ").Append(Artefact)
            .Append(". Each package is listed with its licence, and every distinct licence or notice text ")
            .Append("those packages carry is reproduced once below, with the packages it applies to. ")
            .Append("Reeve itself is under the MIT licence.\n\n");
        builder.Append("## Packages\n\n");
        builder.Append("| Package | Version | Licence | Copyright | Source |\n| --- | --- | --- | --- | --- |\n");
        foreach (var row in rows)
        {
            builder.Append(row).Append('\n');
        }

        if (workRows.Count > 0)
        {
            builder.Append("\n## Works carried inside the files above\n\n");
            builder.Append("These works are copied inside a package's files or into Reeve's own, where the package list cannot see them.\n\n");
            builder.Append("| Work | Version | Licence | Copyright | Shipped | Source |\n| --- | --- | --- | --- | --- | --- |\n");
            foreach (var row in workRows)
            {
                builder.Append(row).Append('\n');
            }
        }

        builder.Append("\n## Licence and notice texts\n");
        foreach (var text in texts.OrderBy(t => t.Title, StringComparer.OrdinalIgnoreCase))
        {
            var fence = new string('~', Math.Max(3, LongestRun(text.Content, '~') + 1));
            builder.Append("\n### ").Append(text.Title).Append("\n\n");
            builder.Append("Applies to: ").Append(string.Join(", ", text.Users.OrderBy(u => u, StringComparer.OrdinalIgnoreCase))).Append("\n\n");
            if (text.Template)
            {
                builder.Append("These packages state this licence by its SPDX identifier and carry no copy of it. The copyright notice of each one is in its row of the tables above.\n\n");
            }

            builder.Append(fence).Append("text\n").Append(text.Content).Append('\n').Append(fence).Append('\n');
        }

        return builder.ToString();
    }

    private void WriteIfChanged(string content)
    {
        if (File.Exists(OutputFile) && File.ReadAllText(OutputFile) == content)
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(OutputFile))!);
        File.WriteAllText(OutputFile, content, new UTF8Encoding(false));
    }

    private static int LongestRun(string content, char c)
    {
        int longest = 0, current = 0;
        foreach (var ch in content)
        {
            current = ch == c ? current + 1 : 0;
            longest = Math.Max(longest, current);
        }

        return longest;
    }

    private static string FirstNonEmpty(params string[] values) =>
        values.Select(v => v.Trim()).FirstOrDefault(v => v.Length > 0) ?? "";

    private static string Cell(string value) =>
        value.Length == 0 ? "—" : Regex.Replace(value, @"\s+", " ").Replace("|", "\\|");

    private sealed class Package
    {
        public Package(string id, string version)
        {
            Id = id;
            Version = version;
        }

        public string Id { get; }

        public string Version { get; }

        public string? Directory { get; set; }
    }

    private sealed class LicenceText
    {
        public LicenceText(string title, string content, bool template)
        {
            Title = title;
            Content = content;
            Template = template;
        }

        public bool Template { get; }

        public string Title { get; }

        public string Content { get; }

        public HashSet<string> Users { get; } = new(StringComparer.Ordinal);
    }
}
