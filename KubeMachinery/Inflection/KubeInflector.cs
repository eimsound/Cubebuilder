using System.Text;
using System.Text.RegularExpressions;

namespace KubeMachinery.Inflection;

/// <summary>
/// Port of gobuffalo/flect inflection rules used by Kubebuilder and Kubernetes CRD pluralization.
/// </summary>
public static partial class KubeInflector
{
    private static readonly HashSet<string> Uncountable = new(StringComparer.OrdinalIgnoreCase)
    {
        "advice", "aircraft", "art", "baggage", "butter", "clothing", "coal", "cotton", "deer",
        "equipment", "experience", "feedback", "fish", "flour", "food", "furniture",
        "homework", "impatience", "information", "jeans", "knowledge", "leather", "love",
        "luggage", "management", "money", "moose", "music", "news", "oil", "patience", "police",
        "polish", "progress", "research", "rice", "salmon", "sand", "series", "sheep", "silk",
        "sms", "soap", "spam", "species", "staff", "sugar", "swine", "talent", "toothpaste",
        "traffic", "travel", "vinegar", "weather", "wood", "wool", "work", "endpoints"
    };

    private static readonly Dictionary<string, string> IrregularSingularToPlural = new(StringComparer.OrdinalIgnoreCase)
    {
        ["addendum"] = "addenda",
        ["alumna"] = "alumnae",
        ["alumnus"] = "alumni",
        ["analysis"] = "analyses",
        ["antenna"] = "antennae",
        ["appendix"] = "appendices",
        ["axis"] = "axes",
        ["bacillus"] = "bacilli",
        ["bacterium"] = "bacteria",
        ["basis"] = "bases",
        ["cactus"] = "cacti",
        ["child"] = "children",
        ["corpus"] = "corpora",
        ["crisis"] = "crises",
        ["criterion"] = "criteria",
        ["curriculum"] = "curricula",
        ["datum"] = "data",
        ["diagnosis"] = "diagnoses",
        ["die"] = "dice",
        ["ellipsis"] = "ellipses",
        ["foot"] = "feet",
        ["formula"] = "formulae",
        ["fungus"] = "fungi",
        ["genus"] = "genera",
        ["goose"] = "geese",
        ["hypothesis"] = "hypotheses",
        ["index"] = "indices",
        ["louse"] = "lice",
        ["man"] = "men",
        ["matrix"] = "matrices",
        ["medium"] = "media",
        ["memorandum"] = "memoranda",
        ["mouse"] = "mice",
        ["nucleus"] = "nuclei",
        ["oasis"] = "oases",
        ["ox"] = "oxen",
        ["parenthesis"] = "parentheses",
        ["person"] = "people",
        ["phenomenon"] = "phenomena",
        ["quota"] = "quotas",
        ["radius"] = "radii",
        ["stimulus"] = "stimuli",
        ["stratum"] = "strata",
        ["syllabus"] = "syllabi",
        ["synopsis"] = "synopses",
        ["thesis"] = "theses",
        ["tooth"] = "teeth",
        ["vertex"] = "vertices",
        ["vita"] = "vitae",
        ["woman"] = "women",
        ["ingress"] = "ingresses",
        ["status"] = "statuses",
        ["campus"] = "campuses",
        ["bus"] = "buses",
        ["alias"] = "aliases",
        ["octopus"] = "octopi",
        ["virus"] = "viruses",
        ["quiz"] = "quizzes",
        ["mesh"] = "meshes",
        ["policy"] = "policies",
        ["proxy"] = "proxies"
    };

    private static readonly Dictionary<string, string> IrregularPluralToSingular;

    // Compound-safe suffixes for lowercase Kubernetes kind concatenation (e.g. networkpolicy -> networkpolicies).
    // Deliberately excludes short traps such as "ox" (sandbox/box), "man" (human/roman), "die" (indie), "louse".
    private static readonly (string Singular, string Plural)[] CompoundSafeIrregularSuffixes =
    [
        ("parenthesis", "parentheses"),
        ("memorandum", "memoranda"),
        ("phenomenon", "phenomena"),
        ("curriculum", "curricula"),
        ("hypothesis", "hypotheses"),
        ("criterion", "criteria"),
        ("diagnosis", "diagnoses"),
        ("addendum", "addenda"),
        ("analysis", "analyses"),
        ("appendix", "appendices"),
        ("ellipsis", "ellipses"),
        ("stimulus", "stimuli"),
        ("syllabus", "syllabi"),
        ("synopsis", "synopses"),
        ("ingress", "ingresses"),
        ("stratum", "strata"),
        ("nucleus", "nuclei"),
        ("antenna", "antennae"),
        ("formula", "formulae"),
        ("octopus", "octopi"),
        ("policy", "policies"),
        ("status", "statuses"),
        ("campus", "campuses"),
        ("matrix", "matrices"),
        ("vertex", "vertices"),
        ("medium", "media"),
        ("crisis", "crises"),
        ("thesis", "theses"),
        ("radius", "radii"),
        ("corpus", "corpora"),
        ("cactus", "cacti"),
        ("fungus", "fungi"),
        ("proxy", "proxies"),
        ("index", "indices"),
        ("basis", "bases"),
        ("alias", "aliases"),
        ("quota", "quotas"),
        ("datum", "data"),
        ("virus", "viruses"),
        ("child", "children"),
        ("mesh", "meshes"),
        ("quiz", "quizzes")
    ];

    private static readonly (Regex Pattern, string Replacement)[] PluralRules =
    [
        (new Regex("(quiz)$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1zes"),
        (new Regex("^(oxen)$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1"),
        (new Regex("^(ox)$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1en"),
        (new Regex("^(m|l)ice$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1ice"),
        (new Regex("(m|l)ouse$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1ice"),
        (new Regex("(matr|vert|ind)(?:ix|ex)$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1ices"),
        (new Regex("(x|ch|ss|sh)$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1es"),
        (new Regex("([^aeiouy]|qu)y$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1ies"),
        (new Regex("(hive)$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1s"),
        (new Regex("(?:([^f])fe|([lr])f)$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1$2ves"),
        (new Regex("sis$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "ses"),
        (new Regex("([ti])a$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1a"),
        (new Regex("([ti])um$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1a"),
        (new Regex("(buffal|tomat|potat|volcan|her)o$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1oes"),
        (new Regex("(bu)s$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1ses"),
        (new Regex("(alias|status)$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1es"),
        (new Regex("(octop|vir)i$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1i"),
        (new Regex("(octop|vir)us$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1i"),
        (new Regex("^(ax|test)is$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1es"),
        (new Regex("s$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "ses"),
        (new Regex("$", RegexOptions.Compiled), "s")
    ];

    private static readonly (Regex Pattern, string Replacement)[] SingularRules =
    [
        (new Regex("(database)s$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1"),
        (new Regex("(quiz)zes$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1"),
        (new Regex("(matr)ices$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1ix"),
        (new Regex("(vert|ind)ices$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1ex"),
        (new Regex("^(ox)en", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1"),
        (new Regex("(alias|status)(es)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1"),
        (new Regex("(octop|vir)(us|i)$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1us"),
        (new Regex("^(a)x[ie]s$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1xis"),
        (new Regex("(cris|test)(is|es)$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1is"),
        (new Regex("(shoe)s$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1"),
        (new Regex("(o)es$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1"),
        (new Regex("(bus)(es)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1"),
        (new Regex("^(m|l)ice$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1ouse"),
        (new Regex("(x|ch|ss|sh)es$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1"),
        (new Regex("(m)ovies$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1ovie"),
        (new Regex("(s)eries$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1eries"),
        (new Regex("([^aeiouy]|qu)ies$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1y"),
        (new Regex("([lr])ves$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1f"),
        (new Regex("(tive)s$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1"),
        (new Regex("(hive)s$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1"),
        (new Regex("([^f])ves$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1fe"),
        (new Regex("(^analy)(sis|ses)$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1sis"),
        (new Regex("((a)naly|(b)a|(d)iagno|(p)arenthe|(p)rogno|(s)ynop|(t)he)(sis|ses)$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1sis"),
        (new Regex("([ti])a$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1um"),
        (new Regex("(n)ews$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1ews"),
        (new Regex("(ss)$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "$1"),
        (new Regex("s$", RegexOptions.IgnoreCase | RegexOptions.Compiled), "")
    ];

    static KubeInflector()
    {
        IrregularPluralToSingular = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (s, p) in IrregularSingularToPlural)
        {
            IrregularPluralToSingular.TryAdd(p, s);
        }
    }

    public static string ResolveResourcePlural(string kind, string? explicitPlural = null, string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPlural)) return explicitPlural.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(explicitPath)) return explicitPath.Trim().ToLowerInvariant();
        return Pluralize(kind.Trim().ToLowerInvariant());
    }

    public static string Pluralize(string word)
    {
        if (string.IsNullOrWhiteSpace(word))
        {
            return word;
        }

        var trimmed = word.Trim();
        if (Uncountable.Contains(trimmed))
        {
            return trimmed;
        }

        if (IrregularSingularToPlural.TryGetValue(trimmed, out var irregular))
        {
            return MatchCase(trimmed, irregular);
        }

        if (IrregularPluralToSingular.ContainsKey(trimmed))
        {
            return trimmed;
        }

        // Check compound suffix matches (e.g., NetworkPolicy -> NetworkPolicies) using safe suffixes only
        foreach (var (s, p) in CompoundSafeIrregularSuffixes)
        {
            if (trimmed.EndsWith(p, StringComparison.OrdinalIgnoreCase)) return trimmed;
            if (trimmed.Length > s.Length && trimmed.EndsWith(s, StringComparison.OrdinalIgnoreCase))
            {
                var prefix = trimmed[..^s.Length];
                var suffix = trimmed[^s.Length..];
                return prefix + MatchCase(suffix, p);
            }
        }

        foreach (var (pattern, replacement) in PluralRules)
        {
            if (pattern.IsMatch(trimmed))
            {
                return pattern.Replace(trimmed, replacement, 1);
            }
        }

        return trimmed + "s";
    }

    public static string Singularize(string word)
    {
        if (string.IsNullOrWhiteSpace(word))
        {
            return word;
        }

        var trimmed = word.Trim();
        if (Uncountable.Contains(trimmed))
        {
            return trimmed;
        }

        if (IrregularPluralToSingular.TryGetValue(trimmed, out var irregular))
        {
            return MatchCase(trimmed, irregular);
        }

        // Compound "bases" usually derives from "base", unlike standalone "bases" (basis).
        if (trimmed.EndsWith("bases", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed[..^1];
        }

        foreach (var (singular, plural) in CompoundSafeIrregularSuffixes)
        {
            if (trimmed.Length > plural.Length && trimmed.EndsWith(plural, StringComparison.OrdinalIgnoreCase))
            {
                return trimmed[..^plural.Length] + MatchCase(trimmed[^plural.Length..], singular);
            }
        }

        foreach (var (pattern, replacement) in SingularRules)
        {
            if (pattern.IsMatch(trimmed))
            {
                return pattern.Replace(trimmed, replacement, 1);
            }
        }

        return trimmed;
    }

    public static string Pascalize(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        var words = SplitWords(input);
        var sb = new StringBuilder();
        foreach (var w in words)
        {
            if (w.Length == 0)
            {
                continue;
            }

            sb.Append(char.ToUpperInvariant(w[0]));
            if (w.Length > 1)
            {
                sb.Append(w[1..].ToLowerInvariant());
            }
        }

        return sb.ToString();
    }

    public static string Camelize(string input)
    {
        var pascal = Pascalize(input);
        if (string.IsNullOrEmpty(pascal))
        {
            return pascal;
        }

        return char.ToLowerInvariant(pascal[0]) + pascal[1..];
    }

    public static string Underscore(string? input) =>
        string.Join('_', SplitWords(input).Select(w => w.ToLowerInvariant()));

    public static string Dasherize(string? input) =>
        string.Join('-', SplitWords(input).Select(w => w.ToLowerInvariant()));

    public static string Capitalize(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return input;
        }

        return char.ToUpperInvariant(input[0]) + input[1..];
    }

    public static string Titleize(string? input) =>
        string.Join(' ', SplitWords(input).Select(w => char.ToUpperInvariant(w[0]) + w[1..].ToLowerInvariant()));

    private static List<string> SplitWords(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return [];

        var words = new List<string>();
        var current = new StringBuilder();

        for (var i = 0; i < input.Length; i++)
        {
            var c = input[i];
            if (!char.IsLetterOrDigit(c))
            {
                if (current.Length > 0)
                {
                    words.Add(current.ToString());
                    current.Clear();
                }

                continue;
            }

            if (current.Length > 0 && char.IsUpper(c))
            {
                var prev = current[^1];
                var nextIsLower = i + 1 < input.Length && char.IsLower(input[i + 1]);
                if (char.IsLower(prev) || char.IsDigit(prev) || (char.IsUpper(prev) && nextIsLower))
                {
                    words.Add(current.ToString());
                    current.Clear();
                }
            }

            current.Append(c);
        }

        if (current.Length > 0)
        {
            words.Add(current.ToString());
        }

        return words;
    }

    private static string MatchCase(string template, string replacement)
    {
        if (template.All(char.IsUpper))
        {
            return replacement.ToUpperInvariant();
        }

        if (template.Length > 0 && char.IsUpper(template[0]))
        {
            return char.ToUpperInvariant(replacement[0]) + replacement[1..];
        }

        return replacement;
    }
}
