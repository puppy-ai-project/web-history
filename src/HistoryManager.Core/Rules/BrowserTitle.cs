using System.Diagnostics.CodeAnalysis;

namespace HistoryManager.Core.Rules;

public static class BrowserTitle
{
    // Restrict cleanup to the edges. Interior joiners can be part of emoji or words.
    private static readonly char[] EdgeCharacters =
    [
        '\u200B', '\u200C', '\u200D', '\u202C', '\u2060',
        '\u2061', '\u2062', '\u2063', '\u2064', '\uFEFF'
    ];

    [return: NotNullIfNotNull(nameof(title))]
    public static string? Clean(string? title) => title?.Trim(EdgeCharacters);
}
