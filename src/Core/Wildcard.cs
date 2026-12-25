using System;
using System.Linq;

namespace DiskTidy.Core;

/// <summary>File name patterns such as "*.log" or "setup*.log|setup*.old". Case-insensitive, like Windows.</summary>
internal sealed class Wildcard
{
    public static readonly Wildcard All = new(null);

    readonly string[] _patterns;
    public string Text { get; }

    public Wildcard(string text)
    {
        Text = string.IsNullOrWhiteSpace(text) ? "*" : text.Trim();
        var parts = Text.Split(new[] { '|', ';' }, StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim().ToUpperInvariant()).ToArray();
        _patterns = parts.Length == 0 || parts.Any(p => p is "*" or "*.*") ? null : parts;
    }

    public bool MatchesAll => _patterns == null;

    public unsafe bool Matches(char* name, int length)
    {
        if (_patterns == null) return true;
        foreach (string p in _patterns) if (Match(p, name, length)) return true;
        return false;
    }

    public unsafe bool Matches(string name) { fixed (char* c = name) return Matches(c, name.Length); }

    static unsafe bool Match(string pattern, char* s, int n)
    {
        int p = 0, i = 0, star = -1, mark = 0;
        while (i < n)
        {
            if (p < pattern.Length && (pattern[p] == '?' || pattern[p] == Upper(s[i]))) { p++; i++; }
            else if (p < pattern.Length && pattern[p] == '*') { star = p++; mark = i; }
            else if (star >= 0) { p = star + 1; i = ++mark; }
            else return false;
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }

    static char Upper(char c) => c is >= 'a' and <= 'z' ? (char)(c - 32) : c < 128 ? c : char.ToUpperInvariant(c);
}
