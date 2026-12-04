using System.Globalization;
using System.Text.RegularExpressions;
using Xunit;

namespace VisualAgentWorkflow.Studio.Tests;

/// <summary>
/// Pure contrast check over the Studio theme token sets (parsed from the shipped CSS), so a new or edited theme cannot fall below
/// WCAG 2.2 AA for the foreground, boundary and focus tokens that the measured browser audit found failing in several themes.
/// Computed ratios only: it does not replace the rendered audit, which also catches colours composited from translucent layers.
/// </summary>
public sealed partial class StudioThemeContrastTests
{
    private static readonly string[] Backgrounds = ["canvas", "surface", "control"];
    private static readonly string[] TextBackgrounds = [.. Backgrounds, "control-hover"];

    // (token, backgrounds, minimum ratio): 4.5 for text, 3 for control boundaries and focus indicators.
    private static readonly (string Token, string[] Against, double Minimum)[] ColorFamily =
    [
        ("text", [.. TextBackgrounds, "selected", "danger-surface", "info-surface"], 4.5),
        ("muted", [.. Backgrounds, "selected", "danger-surface", "info-surface"], 4.5),
        ("accent", TextBackgrounds, 4.5),
        ("success", TextBackgrounds, 4.5),
        ("warning", TextBackgrounds, 4.5),
        ("error", TextBackgrounds, 4.5),
        ("error-text", [.. Backgrounds, "danger-surface"], 4.5),
        ("code", TextBackgrounds, 4.5),
        ("control-border", [.. Backgrounds, "selected"], 3),
        ("focus", [.. Backgrounds, "selected"], 3),
    ];

    private static readonly (string Token, string[] Against, double Minimum)[] GraphFamily =
    [
        ("text", Backgrounds, 4.5), ("muted", Backgrounds, 4.5), ("accent", Backgrounds, 4.5), ("success", Backgrounds, 4.5),
        ("warning", Backgrounds, 4.5), ("error", Backgrounds, 4.5), ("control-border", Backgrounds, 3), ("focus", Backgrounds, 3),
    ];

    public static TheoryData<string> ThemeIds()
    {
        var data = new TheoryData<string>();
        foreach (var id in PickerThemeIds()) data.Add(id);
        return data;
    }

    [Fact]
    public void EveryPickerThemeHasATokenSetAndTheScriptAcceptsIt()
    {
        var ids = PickerThemeIds();
        Assert.True(ids.Count >= 12);
        Assert.Equal(ids.Order(), Themes.Keys.Order());
        var script = File.ReadAllText(Path.Combine(StudioRoot, "wwwroot", "studioTheme.js"));
        foreach (var id in ids) Assert.Contains($"'{id}'", script);
    }

    [Theory]
    [MemberData(nameof(ThemeIds))]
    public void ForegroundBoundaryAndFocusTokensMeetAaAgainstTheirSurfaces(string theme)
    {
        var tokens = Themes[theme];
        var failures = new List<string>();
        Check(tokens, "--vaw-color-", ColorFamily, failures);
        Check(tokens, "--vaw-graph-color-", GraphFamily, failures);
        Check(tokens, "--vaw-color-", [("on-primary", ["primary"], 4.5)], failures);
        Assert.True(failures.Count == 0, $"{theme}: {string.Join("; ", failures)}");
    }

    [Fact]
    public void RatioMatchesTheWcagDefinition()
    {
        Assert.Equal(21, Ratio("#ffffff", "#000000"), 6);
        Assert.Equal(1, Ratio("#777", "#777"), 6);
        Assert.Equal(4.5, Ratio("#767676", "#ffffff"), 1);
    }

    private static void Check(Dictionary<string, string> tokens, string prefix, (string Token, string[] Against, double Minimum)[] pairs, List<string> failures)
    {
        foreach (var (token, against, minimum) in pairs)
            foreach (var background in against)
            {
                var ratio = Ratio(tokens[prefix + token], tokens[prefix + background]);
                if (ratio < minimum) failures.Add($"{prefix}{token} on {background} is {ratio:0.00}:1 (needs {minimum})");
            }
    }

    private static double Ratio(string foreground, string background)
    {
        var (a, b) = (Luminance(foreground), Luminance(background));
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    private static double Luminance(string hex)
    {
        var digits = hex.TrimStart('#');
        if (digits.Length == 3) digits = string.Concat(digits.Select(c => $"{c}{c}"));
        double Channel(int index)
        {
            var value = int.Parse(digits.AsSpan(index * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255d;
            return value <= 0.03928 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(0) + 0.7152 * Channel(1) + 0.0722 * Channel(2);
    }

    private static string StudioRoot => Path.Combine(RepositoryRoot, "src", "VisualAgentWorkflow.Studio");

    private static string RepositoryRoot
    {
        get
        {
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (root is not null && root.GetFiles("*.slnx").Length == 0) root = root.Parent;
            return root?.FullName ?? throw new InvalidOperationException("Repository root not found.");
        }
    }

    private static List<string> PickerThemeIds() =>
        [.. OptionValue().Matches(File.ReadAllText(Path.Combine(StudioRoot, "Components", "StudioThemePicker.razor"))).Select(m => m.Groups[1].Value)];

    /// <summary>Theme id to its custom properties; the default theme is the unscoped <c>.vaw-app</c> block.</summary>
    private static Dictionary<string, Dictionary<string, string>> Themes { get; } = LoadThemes();

    private static Dictionary<string, Dictionary<string, string>> LoadThemes()
    {
        var css = string.Concat(new[] { "studio.css", "studio-theme-polish.css" }.Select(f => File.ReadAllText(Path.Combine(StudioRoot, "wwwroot", f))));
        var themes = new Dictionary<string, Dictionary<string, string>>();
        foreach (Match block in ThemeBlock().Matches(css))
        {
            var id = block.Groups[1].Success ? block.Groups[1].Value : "dark";
            var tokens = Token().Matches(block.Groups[2].Value).ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
            if (tokens.Count == 0) continue;
            if (!themes.TryGetValue(id, out var existing)) themes[id] = existing = [];
            foreach (var (name, value) in tokens) existing[name] = value;
        }
        return themes;
    }

    [GeneratedRegex("""<option value="([^"]+)">""")]
    private static partial Regex OptionValue();

    [GeneratedRegex("""(?::root\[data-vaw-theme="([^"]+)"\]\s+)?\.vaw-app\s*\{([^}]*)\}""")]
    private static partial Regex ThemeBlock();

    [GeneratedRegex("""(--vaw-(?:graph-)?color-[a-z-]+):\s*(#[0-9a-fA-F]{3,6})\s*;""")]
    private static partial Regex Token();
}
