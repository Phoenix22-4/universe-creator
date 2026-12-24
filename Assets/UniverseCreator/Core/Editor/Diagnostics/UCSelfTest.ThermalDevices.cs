#if UNITY_EDITOR_WIN
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace UniverseCreator.Editor.Diagnostics
{
    public static partial class UCSelfTest
    {
        private sealed partial class ThermalSuite
        {
            private const string AndroidDeferred = "NOT DONE - waiting for game build";
            private const string UnityHexField = "_typelessdata: ";
            private static readonly string[] DeviceSettingTerms =
            {
                "deviceModel", "deviceName", "processorType", "graphicsDeviceName", "systemMemorySize",
                "processorCount", "targetFrameRate", "deviceRam", "memoryMiB", "targetFps", "frameRateTarget"
            };
            private static readonly Regex DeviceSetting = new Regex(
                @"(?:deviceModel|deviceName|processorType|graphicsDeviceName)\s*(?:==|!=)|" +
                @"(?:systemMemorySize|processorCount|targetFrameRate)\s*(?:=|[<>]=?|==|!=)\s*-?\d|" +
                @"\b(?:deviceRam|memoryMiB|targetFps|frameRateTarget)\w*\s*[:=]\s*-?\d",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

            internal async Task AuditDeviceAdaptability()
            {
                string root = Environment.GetEnvironmentVariable("UC_THERMAL_REFERENCE_ROOT") ?? Project;
                string register = Path.Combine(root, "ANDROID_MEASUREMENT.md");
                Check(File.Exists(register), "Shared Android measurement register exists.");
                if (!File.Exists(register)) return;

                string[] lines = File.ReadAllLines(register);
                AuditAndroidRegister(lines);
                string termsLine = lines.FirstOrDefault(line =>
                    line.StartsWith("**S8 reference terms** ", StringComparison.Ordinal)) ?? "";
                string[] terms = Regex.Matches(termsLine, "`([^`]+)`").Cast<Match>()
                    .Select(match => match.Groups[1].Value).ToArray();
                Check(terms.Length > 0, "Device aliases are supplied by the shared register.");
                if (terms.Length == 0) return;
                var aliases = new Regex(@"(?<![\w-])(?:" + string.Join("|", terms.Select(Regex.Escape)) + @")(?![\w-])",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                var (files, hits) = await Task.Run(() => AuditDeviceSource(root, terms, aliases));
                foreach (var (relative, number, alias) in hits)
                {
                    Write($"MEASURED S8 {(alias ? "device alias" : "numeric or identity candidate")} {relative}:{number}");
                    // Report existing candidates for review. Scope enforcement applies to this integration.
                    bool integrationFile = relative.IndexOf("Thermal", StringComparison.OrdinalIgnoreCase) >= 0 &&
                        relative.StartsWith(Path.Combine("Assets", "UniverseCreator"), StringComparison.OrdinalIgnoreCase);
                    Check(!integrationFile, "No device candidate in the thermal integration: " + relative + ":" + number);
                }
                Check(files > 0, "Project source and settings were available to scan.");
                Write($"MEASURED S8 source/settings files={files}, candidate lines={hits.Count}. Review existing candidates for device ties.");
            }

            private void AuditAndroidRegister(string[] lines)
            {
                int checksHeading = Array.IndexOf(lines, "## Checks and measurements");
                int resultsHeading = Array.IndexOf(lines, "## Device results");
                Check(checksHeading >= 0 && resultsHeading > checksHeading, "Register has separate checks and results sections.");
                if (checksHeading < 0 || resultsHeading <= checksHeading) return;

                string[][] rows = AndroidTableRows(lines.Skip(checksHeading + 1)
                    .TakeWhile(line => !line.StartsWith("## ", StringComparison.Ordinal)));
                Check(rows.Length > 2 && rows[0].Length == 9 && rows[0][0] == "ID" &&
                    rows[0][7] == "Status" && rows[0][8] == "Result per device", "Register has the expected measurement columns.");
                var ids = new HashSet<string>(StringComparer.Ordinal);
                foreach (string[] row in rows.Skip(2))
                {
                    string id = row[0];
                    Check(Regex.IsMatch(id, @"^AM-\d{2,}$") && ids.Add(id), "Unique Android register ID " + id);
                    Check(row.Length == 9 && row.Take(8).All(field => field.Length > 0) &&
                        row[7] == AndroidDeferred && row[8].Length == 0, "Deferred and empty result for " + id);
                }
                Check(ids.Contains("AM-01") && ids.Contains("AM-02") && ids.Contains("AM-03"),
                    "Accelerator exclusion, reference device and terrain parity entries are present.");

                string[][] results = AndroidTableRows(lines.Skip(resultsHeading + 1)
                    .TakeWhile(line => !line.StartsWith("## ", StringComparison.Ordinal)));
                string[] headings = { "Device model", "Codename", "Android version", "Chip", "RAM",
                    "Build ID", "Date", "Metric values", "Notes" };
                Check(results.Length == 2 && results[0].SequenceEqual(headings) &&
                    results[1].Length == headings.Length, "Device results contains headers and no data rows.");
                Write($"MEASURED Android register entries={ids.Count}, device result rows={Math.Max(0, results.Length - 2)}.");
            }

            private static string[][] AndroidTableRows(IEnumerable<string> lines) =>
                lines.Select(line => line.Trim()).Where(line => line.StartsWith("|", StringComparison.Ordinal))
                    .Select(line => line.Trim('|').Split('|').Select(cell => cell.Trim()).ToArray()).ToArray();

            private static (int Files, List<(string Path, int Line, bool Alias)> Hits) AuditDeviceSource(
                string root, string[] terms, Regex aliases)
            {
                var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    ".cs", ".cpp", ".cc", ".c", ".h", ".hpp", ".compute", ".shader", ".hlsl", ".cginc",
                    ".asset", ".prefab", ".unity", ".json", ".asmdef", ".asmref", ".xml", ".gradle",
                    ".uss", ".uxml", ".txt", ".ps1", ".js", ".ts", ".java", ".kt", ".yaml", ".yml"
                };
                int files = 0;
                var hits = new List<(string Path, int Line, bool Alias)>();
                // The fast reader discards a field only when its entire alphabet rules out every search term.
                bool canOmitHex = terms.Concat(DeviceSettingTerms).All(term =>
                    term.All(ch => ch <= 127) && term.Any(ch =>
                        !Uri.IsHexDigit(ch) && ch != '\t' && UnityHexField.IndexOf(char.ToLowerInvariant(ch)) < 0));
                foreach (string directory in new[] { "Assets", "Packages", "ProjectSettings" })
                foreach (string path in DeviceSourceFiles(Path.Combine(root, directory), extensions))
                {
                    files++;
                    string relative = path.Substring(root.TrimEnd('\\', '/').Length + 1);
                    void Inspect(string line, int number)
                    {
                        bool alias = ContainsAuditTerm(line, terms) && aliases.IsMatch(line);
                        bool candidate = ContainsAuditTerm(line, DeviceSettingTerms) && DeviceSetting.IsMatch(line);
                        if (alias || candidate) hits.Add((relative, number, alias));
                    }

                    if (canOmitHex && Path.GetExtension(path).Equals(".asset", StringComparison.OrdinalIgnoreCase) &&
                        new FileInfo(path).Length >= 4 * 1024 * 1024)
                    {
                        int before = hits.Count;
                        if (ReadLargeUnityAsset(path, Inspect)) continue;
                        hits.RemoveRange(before, hits.Count - before);
                    }
                    int number = 0;
                    foreach (string line in File.ReadLines(path))
                        Inspect(line, ++number);
                }
                return (files, hits);
            }

            private static bool ReadLargeUnityAsset(string path, Action<string, int> inspect)
            {
                // Unity can serialize a texture's pixels as one very long hexadecimal line.
                // Validate the entire field in chunks and fall back to ordinary scanning for other content.
                using var reader = new StreamReader(path);
                var buffer = new char[32 * 1024];
                var pending = new StringBuilder();
                int number = 1;
                bool hex = false;
                bool afterCarriageReturn = false;
                int read;
                while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ReadOnlySpan<char> remaining = buffer.AsSpan(0, read);
                    while (!remaining.IsEmpty)
                    {
                        if (afterCarriageReturn && remaining[0] == '\n') remaining = remaining.Slice(1);
                        afterCarriageReturn = false;
                        if (remaining.IsEmpty) break;
                        int end = remaining.IndexOfAny('\r', '\n');
                        var part = end < 0 ? remaining : remaining.Slice(0, end);
                        if (end < 0 && !hex && pending.Length == 0)
                        {
                            int indent = 0;
                            while (indent < part.Length && (part[indent] == ' ' || part[indent] == '\t')) indent++;
                            if (part.Slice(indent).StartsWith(UnityHexField.AsSpan(), StringComparison.Ordinal))
                            {
                                part = part.Slice(indent + UnityHexField.Length);
                                hex = true;
                            }
                        }
                        if (hex)
                        {
                            foreach (char ch in part)
                                if (!Uri.IsHexDigit(ch)) return false;
                        }
                        else pending.Append(part);
                        if (end < 0) break;
                        if (!hex) inspect(pending.ToString(), number);
                        number++;
                        pending.Clear();
                        hex = false;
                        afterCarriageReturn = remaining[end] == '\r';
                        remaining = remaining.Slice(end + 1);
                    }
                }
                if (pending.Length > 0) inspect(pending.ToString(), number);
                return true;
            }

            private static bool ContainsAuditTerm(string line, string[] terms)
            {
                foreach (string term in terms)
                    if (line.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                return false;
            }

            private static IEnumerable<string> DeviceSourceFiles(string directory, HashSet<string> extensions)
            {
                if (!Directory.Exists(directory)) yield break;
                foreach (string file in Directory.EnumerateFiles(directory))
                    if (extensions.Contains(Path.GetExtension(file)) &&
                        !Path.GetFileName(file).StartsWith(".env", StringComparison.OrdinalIgnoreCase))
                        yield return file;
                foreach (string child in Directory.EnumerateDirectories(directory))
                {
                    string name = Path.GetFileName(child);
                    if (name.StartsWith(".", StringComparison.Ordinal) || name == "_backup" || name == "_retired" ||
                        (File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
                    foreach (string file in DeviceSourceFiles(child, extensions)) yield return file;
                }
            }
        }
    }
}
#endif
