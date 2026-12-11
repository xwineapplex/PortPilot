using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using PortPilot_Project.Properties;

namespace PortPilot.Tests;

public sealed class LocalizationResourceParityTests
{
    private static readonly Regex PlaceholderPattern = new(@"\{(\d+)(?:[^}]*)\}", RegexOptions.Compiled);

    [Fact]
    public void EnglishAndTraditionalChineseResourceFiles_ContainIdenticalKeysAndPlaceholders()
    {
        var repoRoot = LocateRepositoryRoot();
        var englishPath = Path.Combine(repoRoot, "Properties", "Resources.resx");
        var zhHantPath = Path.Combine(repoRoot, "Properties", "Resources.zh-Hant.resx");

        var englishEntries = LoadResxEntries(englishPath);
        var zhHantEntries = LoadResxEntries(zhHantPath);

        var missingInZhHant = englishEntries.Keys.Except(zhHantEntries.Keys, StringComparer.Ordinal).OrderBy(k => k).ToArray();
        var extraInZhHant = zhHantEntries.Keys.Except(englishEntries.Keys, StringComparer.Ordinal).OrderBy(k => k).ToArray();

        Assert.Empty(missingInZhHant);
        Assert.Empty(extraInZhHant);

        foreach (var (key, englishValue) in englishEntries)
        {
            var zhHantValue = zhHantEntries[key];
            Assert.False(string.IsNullOrWhiteSpace(englishValue), $"English resource '{key}' must not be empty.");
            Assert.False(string.IsNullOrWhiteSpace(zhHantValue), $"Traditional Chinese resource '{key}' must not be empty.");

            var englishPlaceholders = ExtractPlaceholders(englishValue);
            var zhHantPlaceholders = ExtractPlaceholders(zhHantValue);
            Assert.Equal(englishPlaceholders, zhHantPlaceholders);
        }

        var wrapperProperties = typeof(Resources)
            .GetProperties(BindingFlags.Public | BindingFlags.Static)
            .Where(p => p.PropertyType == typeof(string))
            .Select(p => p.Name)
            .ToArray();

        foreach (var propertyName in wrapperProperties)
        {
            Assert.True(
                englishEntries.ContainsKey(propertyName),
                $"Resources.{propertyName} has no matching key in Properties/Resources.resx.");
        }
    }

    private static Dictionary<string, string> LoadResxEntries(string path)
    {
        Assert.True(File.Exists(path), $"Expected resource file at '{path}'.");
        var document = XDocument.Load(path);
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var dataElement in document.Root?.Elements("data") ?? [])
        {
            var key = dataElement.Attribute("name")?.Value;
            Assert.False(string.IsNullOrWhiteSpace(key), $"Found <data> element without name in '{path}'.");
            Assert.True(
                entries.TryAdd(key!, dataElement.Element("value")?.Value ?? string.Empty),
                $"Duplicate resource key '{key}' in '{path}'.");
        }

        return entries;
    }

    private static IReadOnlySet<string> ExtractPlaceholders(string template)
        => PlaceholderPattern
            .Matches(template)
            .Select(m => m.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);

    private static string LocateRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "PortPilot-Project.csproj")))
                return current.FullName;

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing PortPilot-Project.csproj.");
    }
}
