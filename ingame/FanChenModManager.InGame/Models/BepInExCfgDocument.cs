using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace FanChenModManager.InGame.Models;

public enum CfgWidgetKind
{
    Switch,
    Select,
    Stepper,
    Hotkey,
    Text,
}

public sealed class CfgEntryModel
{
    public string Section { get; init; } = "General";
    public string Key { get; init; } = "";
    public string Value { get; set; } = "";
    public string OriginalValue { get; set; } = "";
    public string? DefaultValue { get; init; }
    public string SettingType { get; init; } = "String";
    public string Description { get; init; } = "";
    public List<string> AcceptableValues { get; init; } = new();
    public bool HasRange { get; init; }
    public double RangeMin { get; init; }
    public double RangeMax { get; init; }
    public bool IsFloat { get; init; }
    public CfgWidgetKind Widget { get; init; } = CfgWidgetKind.Text;

    public bool IsModified => !string.Equals(Value, OriginalValue, StringComparison.Ordinal);
    public bool CanResetToDefault => !string.IsNullOrEmpty(DefaultValue) && !string.Equals(Value, DefaultValue, StringComparison.Ordinal);
}

public sealed class CfgSectionModel
{
    public string Name { get; init; } = "General";
    public List<CfgEntryModel> Entries { get; } = new();
}

/// <summary>
/// Dual-mode lossless BepInEx .cfg parser and serializer.
/// Preserves UTF-8 BOM, CRLF/LF line endings, comments, blank lines, and untouched keys 100% intact.
/// </summary>
public sealed class BepInExCfgDocument
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly UTF8Encoding Utf8WithBom = new(true);
    private static readonly Regex RangeRegex = new(@"From\s+([+-]?\d+(?:\.\d+)?)\s+to\s+([+-]?\d+(?:\.\d+)?)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex KeycodeHintRegex = new(@"(hotkey|shortcut|keybind|key)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public string FilePath { get; }
    public string FileName => Path.GetFileName(FilePath);
    public string? HeaderDescription { get; private set; }
    public List<CfgSectionModel> Sections { get; } = new();

    private bool _hasBom;
    private string _newline = "\r\n";
    private bool _trailingNewline = true;
    private string[] _rawLines = Array.Empty<string>();

    private BepInExCfgDocument(string filePath)
    {
        FilePath = filePath;
    }

    public bool HasUnsavedChanges => Sections.Any(s => s.Entries.Any(e => e.IsModified));

    public static BepInExCfgDocument Load(string filePath)
    {
        var doc = new BepInExCfgDocument(filePath);
        if (!File.Exists(filePath))
        {
            return doc;
        }

        byte[] raw = File.ReadAllBytes(filePath);
        doc._hasBom = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF;
        doc._newline = ContainsCrLf(raw) ? "\r\n" : "\n";

        string text = doc._hasBom
            ? Encoding.UTF8.GetString(raw, 3, raw.Length - 3)
            : Encoding.UTF8.GetString(raw);

        doc._trailingNewline = text.EndsWith("\n", StringComparison.Ordinal);
        string[] lines = text.Replace("\r\n", "\n").Split('\n');
        if (doc._trailingNewline && lines.Length > 0 && lines[^1].Length == 0)
        {
            lines = lines[..^1];
        }
        doc._rawLines = lines;
        doc.ParseLines(lines);
        return doc;
    }

    private void ParseLines(string[] lines)
    {
        var headerLines = new List<string>();
        var sectionMap = new Dictionary<string, CfgSectionModel>(StringComparer.OrdinalIgnoreCase);

        string? currentSection = null;
        var descLines = new List<string>();
        string? declaredType = null;
        string? defaultValue = null;
        var acceptableValues = new List<string>();
        bool hasRange = false;
        double rangeMin = 0;
        double rangeMax = 0;
        bool isFloatRange = false;

        void ResetMeta()
        {
            descLines.Clear();
            declaredType = null;
            defaultValue = null;
            acceptableValues = new List<string>();
            hasRange = false;
            rangeMin = 0;
            rangeMax = 0;
            isFloatRange = false;
        }

        foreach (string rawLine in lines)
        {
            string stripped = rawLine.Trim();
            if (stripped.Length == 0)
            {
                if (currentSection == null && descLines.Count > 0)
                {
                    headerLines.AddRange(descLines);
                }
                ResetMeta();
                continue;
            }

            if (stripped.StartsWith("[", StringComparison.Ordinal) && stripped.EndsWith("]", StringComparison.Ordinal))
            {
                if (currentSection == null && descLines.Count > 0)
                {
                    headerLines.AddRange(descLines);
                }
                ResetMeta();
                string secName = stripped.Substring(1, stripped.Length - 2).Trim();
                currentSection = secName;
                if (!sectionMap.ContainsKey(secName))
                {
                    var secObj = new CfgSectionModel { Name = secName };
                    sectionMap[secName] = secObj;
                    Sections.Add(secObj);
                }
                continue;
            }

            if (stripped.StartsWith("##", StringComparison.Ordinal))
            {
                string body = stripped.Substring(2).Trim();
                if (currentSection == null)
                {
                    if (body.Length > 0)
                    {
                        headerLines.Add(body);
                    }
                }
                else if (body.Length > 0)
                {
                    descLines.Add(body);
                }
                continue;
            }

            if (stripped.StartsWith("#", StringComparison.Ordinal) || stripped.StartsWith(";", StringComparison.Ordinal))
            {
                string meta = stripped.Substring(1).Trim();
                if (meta.StartsWith("Setting type:", StringComparison.OrdinalIgnoreCase))
                {
                    declaredType = meta.Substring("Setting type:".Length).Trim();
                }
                else if (meta.StartsWith("Default value:", StringComparison.OrdinalIgnoreCase))
                {
                    defaultValue = meta.Substring("Default value:".Length).Trim();
                }
                else if (meta.StartsWith("Acceptable values:", StringComparison.OrdinalIgnoreCase))
                {
                    string rawVals = meta.Substring("Acceptable values:".Length).Trim();
                    acceptableValues = rawVals
                        .Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .Select(v => v.Trim())
                        .Where(v => v.Length > 0)
                        .ToList();
                }
                else if (meta.StartsWith("Acceptable value range:", StringComparison.OrdinalIgnoreCase))
                {
                    Match m = RangeRegex.Match(meta);
                    if (m.Success &&
                        double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double lo) &&
                        double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double hi))
                    {
                        hasRange = true;
                        rangeMin = lo;
                        rangeMax = hi;
                        isFloatRange = m.Groups[1].Value.Contains('.') || m.Groups[2].Value.Contains('.');
                    }
                }
                continue;
            }

            int eqIdx = rawLine.IndexOf('=');
            if (eqIdx > 0)
            {
                if (currentSection == null)
                {
                    currentSection = "General";
                    if (!sectionMap.ContainsKey(currentSection))
                    {
                        var secObj = new CfgSectionModel { Name = currentSection };
                        sectionMap[currentSection] = secObj;
                        Sections.Add(secObj);
                    }
                }

                string key = rawLine.Substring(0, eqIdx).Trim();
                string val = rawLine.Substring(eqIdx + 1).Trim();

                (string sType, CfgWidgetKind widget, bool isFloat) = InferTypeAndWidget(
                    key, val, declaredType, acceptableValues, hasRange, isFloatRange);

                var entry = new CfgEntryModel
                {
                    Section = currentSection,
                    Key = key,
                    Value = val,
                    OriginalValue = val,
                    DefaultValue = defaultValue,
                    SettingType = sType,
                    Description = string.Join(" ", descLines),
                    AcceptableValues = acceptableValues,
                    HasRange = hasRange,
                    RangeMin = rangeMin,
                    RangeMax = rangeMax,
                    IsFloat = isFloat,
                    Widget = widget,
                };
                sectionMap[currentSection].Entries.Add(entry);
                ResetMeta();
            }
        }

        HeaderDescription = headerLines.Count > 0 ? string.Join(" ", headerLines) : null;
    }

    private static (string SettingType, CfgWidgetKind Widget, bool IsFloat) InferTypeAndWidget(
        string key,
        string val,
        string? declaredType,
        List<string> acceptableValues,
        bool hasRange,
        bool isFloatRange)
    {
        if (!string.IsNullOrWhiteSpace(declaredType))
        {
            string dt = declaredType.Trim();
            string low = dt.ToLowerInvariant();
            if (low is "boolean" or "bool")
            {
                return ("Boolean", CfgWidgetKind.Switch, false);
            }
            if (low is "keyboardshortcut" or "keycode")
            {
                return (dt, CfgWidgetKind.Hotkey, false);
            }
            if (acceptableValues.Count > 0)
            {
                return (dt, CfgWidgetKind.Select, false);
            }
            if (low is "int32" or "int64" or "int16" or "byte" or "uint32")
            {
                return (dt, CfgWidgetKind.Stepper, false);
            }
            if (low is "single" or "double" or "float" or "decimal")
            {
                return (dt, CfgWidgetKind.Stepper, true);
            }
            if (KeycodeHintRegex.IsMatch(key))
            {
                return (dt, CfgWidgetKind.Hotkey, false);
            }
            return (dt, CfgWidgetKind.Text, false);
        }

        if (val.Equals("true", StringComparison.OrdinalIgnoreCase) ||
            val.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            return ("Boolean", CfgWidgetKind.Switch, false);
        }
        if (KeycodeHintRegex.IsMatch(key))
        {
            return ("KeyCode", CfgWidgetKind.Hotkey, false);
        }
        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            return ("Int32", CfgWidgetKind.Stepper, false);
        }
        if (double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out _) && val.Contains('.'))
        {
            return ("Single", CfgWidgetKind.Stepper, true);
        }
        if (hasRange)
        {
            return (isFloatRange ? "Single" : "Int32", CfgWidgetKind.Stepper, isFloatRange);
        }
        return ("String", CfgWidgetKind.Text, false);
    }

    public bool Save()
    {
        if (!File.Exists(FilePath))
        {
            return false;
        }

        var lookup = new Dictionary<string, CfgEntryModel>(StringComparer.OrdinalIgnoreCase);
        foreach (CfgSectionModel sec in Sections)
        {
            foreach (CfgEntryModel entry in sec.Entries)
            {
                lookup[$"{sec.Name}\u001F{entry.Key}"] = entry;
            }
        }

        string currentSection = "General";
        var outLines = new List<string>(_rawLines.Length);

        foreach (string line in _rawLines)
        {
            string stripped = line.Trim();
            if (stripped.StartsWith("[", StringComparison.Ordinal) && stripped.EndsWith("]", StringComparison.Ordinal))
            {
                currentSection = stripped.Substring(1, stripped.Length - 2).Trim();
                outLines.Add(line);
                continue;
            }

            if (!stripped.StartsWith("#", StringComparison.Ordinal) &&
                !stripped.StartsWith(";", StringComparison.Ordinal))
            {
                int eqIdx = line.IndexOf('=');
                if (eqIdx > 0)
                {
                    string key = line.Substring(0, eqIdx).Trim();
                    if (lookup.TryGetValue($"{currentSection}\u001F{key}", out CfgEntryModel? entry))
                    {
                        outLines.Add($"{key} = {entry.Value}");
                        entry.OriginalValue = entry.Value;
                        continue;
                    }
                }
            }

            outLines.Add(line);
        }

        string joined = string.Join(_newline, outLines) + (_trailingNewline ? _newline : "");
        Encoding enc = _hasBom ? Utf8WithBom : Utf8NoBom;
        string tmp = FilePath + ".tmp";
        File.WriteAllBytes(tmp, enc.GetBytes(joined));
        File.Move(tmp, FilePath, overwrite: true);
        return true;
    }

    public static bool TryReadKey(string filePath, string section, string key, out string value)
    {
        value = "";
        if (!File.Exists(filePath))
        {
            return false;
        }
        try
        {
            BepInExCfgDocument doc = Load(filePath);
            CfgSectionModel? sec = doc.Sections.FirstOrDefault(s => s.Name.Equals(section, StringComparison.OrdinalIgnoreCase));
            CfgEntryModel? entry = sec?.Entries.FirstOrDefault(e => e.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (entry != null)
            {
                value = entry.Value;
                return true;
            }
        }
        catch
        {
            // Ignore malformed cfg
        }
        return false;
    }

    public static bool UpdateSingleKeyLossless(string filePath, string section, string key, string newValue)
    {
        if (!File.Exists(filePath))
        {
            return false;
        }
        BepInExCfgDocument doc = Load(filePath);
        CfgSectionModel? sec = doc.Sections.FirstOrDefault(s => s.Name.Equals(section, StringComparison.OrdinalIgnoreCase));
        CfgEntryModel? entry = sec?.Entries.FirstOrDefault(e => e.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (entry == null)
        {
            return false;
        }
        entry.Value = newValue;
        return doc.Save();
    }

    private static bool ContainsCrLf(byte[] raw)
    {
        for (int i = 0; i + 1 < raw.Length; i++)
        {
            if (raw[i] == (byte)'\r' && raw[i + 1] == (byte)'\n')
            {
                return true;
            }
        }
        return false;
    }
}
