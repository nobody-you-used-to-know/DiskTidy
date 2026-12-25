using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;

namespace DiskTidy.Core;

/// <summary>All texts, from Assets\strings.txt: one line per text, "key | English | Deutsch".</summary>
internal static class Text
{
    public static readonly string[] Languages = { "en", "de" };
    static readonly Dictionary<string, string[]> All = Load();
    static int _language = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "de" ? 1 : 0;

    public static CultureInfo Culture { get; private set; } = CultureFor(_language);
    public static IEnumerable<KeyValuePair<string, string[]>> Entries => All;

    /// <summary>"en", "de", or anything else for the language of Windows.</summary>
    public static void Use(string language)
    {
        int i = Array.IndexOf(Languages, language);
        _language = i >= 0 ? i : CultureInfo.InstalledUICulture.TwoLetterISOLanguageName == "de" || CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "de" ? 1 : 0;
        Culture = CultureFor(_language);
    }

    // Keep the user's own number and date formats when they already match the language.
    static CultureInfo CultureFor(int language) =>
        CultureInfo.CurrentCulture.TwoLetterISOLanguageName == Languages[language] ? CultureInfo.CurrentCulture : CultureInfo.GetCultureInfo(language == 1 ? "de-DE" : "en-US");

    public static string Get(string key) => Find(key) ?? "[" + key + "]";
    public static string Find(string key) => key != null && All.TryGetValue(key, out string[] t) ? t[_language] : null;
    public static string Format(string key, params object[] args) => string.Format(Culture, Get(key), args);
    /// <summary>Picks "key.one" for exactly one and "key.many" otherwise.</summary>
    public static string Count(string key, long n) => Format(key + (n == 1 ? ".one" : ".many"), Size.Count(n));
    public static string Days(int n) => Count("set.days", n);

    static Dictionary<string, string[]> Load()
    {
        var all = new Dictionary<string, string[]>(StringComparer.Ordinal);
        using var reader = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("strings.txt"));
        while (reader.ReadLine() is string line)
        {
            if (line.Length == 0 || line[0] == '#') continue;
            string[] p = line.Split('|');
            if (p.Length != 3) throw new InvalidDataException("strings.txt: " + line);
            all.Add(p[0].Trim(), new[] { p[1].Trim().Replace("\\n", "\n"), p[2].Trim().Replace("\\n", "\n") });
        }
        return all;
    }
}
