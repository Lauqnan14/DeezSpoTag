using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Every theme aliases its text colors to the brand color, so a dark brand
/// color can silently make body text unreadable. Text must keep WCAG AA
/// (4.5:1) against every background the theme defines.
/// </summary>
public sealed class ThemeContrastGuardrailTest
{
    private static string ThemesCss => File.ReadAllText(Path.Join(
        TestSourcePaths.RepositoryRoot, "DeezSpoTag.Web", "wwwroot", "css", "themes.css"));

    [Fact]
    public void EveryThemeTextColorMeetsWcagAaOnItsBackgrounds()
    {
        var css = Regex.Replace(ThemesCss, @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
        var checkedBlocks = 0;

        foreach (Match block in Regex.Matches(css, @"(\.theme-[\w-]+|:root)\s*\{([^{}]*)\}"))
        {
            var variables = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (Match variable in Regex.Matches(block.Groups[2].Value, @"--([\w-]+):\s*([^;]+);"))
            {
                variables[variable.Groups[1].Value] = variable.Groups[2].Value.Trim();
            }

            if (!variables.TryGetValue("primary-color", out var primary) || !primary.StartsWith('#'))
            {
                continue;
            }

            var text = variables.GetValueOrDefault("text-primary", primary);
            if (text.StartsWith("var(", StringComparison.Ordinal))
            {
                text = primary;
            }

            if (!text.StartsWith('#'))
            {
                continue;
            }

            var backgrounds = new[] { "bg-primary", "bg-secondary", "bg-tertiary", "bg-quaternary" }
                .Select(name => variables.GetValueOrDefault(name))
                .Where(value => value?.StartsWith('#') == true)
                .ToList();
            if (backgrounds.Count == 0)
            {
                continue;
            }

            checkedBlocks++;
            foreach (var background in backgrounds)
            {
                var ratio = ContrastRatio(text, background!);
                Assert.True(
                    ratio >= 4.5,
                    $"{block.Groups[1].Value.Trim()}: text {text} on {background} is {ratio:0.00}:1, needs 4.5:1");
            }
        }

        Assert.True(checkedBlocks > 10, $"Only {checkedBlocks} theme blocks were checked; the parser probably stopped matching.");
    }

    private static double ContrastRatio(string first, string second)
    {
        var lighter = Math.Max(Luminance(first), Luminance(second));
        var darker = Math.Min(Luminance(first), Luminance(second));
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static double Luminance(string hex)
    {
        var value = hex.TrimStart('#');
        static double Channel(string component)
        {
            var normalized = int.Parse(component, System.Globalization.NumberStyles.HexNumber) / 255.0;
            return normalized <= 0.03928
                ? normalized / 12.92
                : Math.Pow((normalized + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(value[..2]) + 0.7152 * Channel(value[2..4]) + 0.0722 * Channel(value[4..6]);
    }
}
