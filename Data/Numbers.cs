using System.Text.RegularExpressions;

namespace LeesBybel;


public enum NumberKind : byte { Cardinal, Ordinal, Plural }

/// <summary>
/// The numbers the AOV spells out, read once from the folded text: each whole
/// number with its value and kind ("negen-en-negentig" 99, "tweehonderd" 200, "derde" 3rd, "duisende" thousands).
/// A number is a run of number words joined by hyphens or written as one word; a query's digits find only a whole
/// number of exactly that value, never a number word inside a bigger one ("30" not in "honderd-en-dertig").
/// Fractions ("een-tiende", "twee-tiendes") and runs that make no number ("twee-twee") are no numbers. In a run with
/// other words ("Sewe-ster") each number word stands alone.
/// </summary>
public sealed partial class NumberIndex
{
    enum Part : byte { Unit, Ten, Hundred, Thousand, Million, And }

    // Value, part and kind of each number word, as folded; ordinals end in -de or -ste (sewende, agtste), plurals in -e.
    // A fraction's denominator (tiendes, derdes) is listed as null: a run holding one is no number.
    static readonly Dictionary<string, (long Value, Part Part, NumberKind Kind)?> Pieces = BuildPieces();

    static Dictionary<string, (long, Part, NumberKind)?> BuildPieces()
    {
        var d = new Dictionary<string, (long, Part, NumberKind)?> { ["en"] = (0, Part.And, NumberKind.Cardinal) };
        string[] units = ["een", "twee", "drie", "vier", "vyf", "ses", "sewe", "agt", "nege", "tien", "elf", "twaalf",
            "dertien", "veertien", "vyftien", "sestien", "sewentien", "agttien", "negentien"];
        string[] tens = ["twintig", "dertig", "veertig", "vyftig", "sestig", "sewentig", "tagtig", "negentig"];
        var cardinal = new List<(string, long, Part)>();
        for (int i = 0; i < units.Length; i++) cardinal.Add((units[i], i + 1, Part.Unit));
        cardinal.Add(("sewen", 7, Part.Unit));   // before -en- ("sewen-en-twintig") and in sewende
        cardinal.Add(("negen", 9, Part.Unit));
        for (int i = 0; i < tens.Length; i++) cardinal.Add((tens[i], 20 + 10 * i, Part.Ten));
        cardinal.Add(("honderd", 100, Part.Hundred));
        cardinal.Add(("duisend", 1000, Part.Thousand));
        cardinal.Add(("miljoen", 1_000_000, Part.Million));   // only alone in the AOV: "’n miljoen" (1 Kron 22:14, 2 Kron 14:9)
        foreach (var (w, v, p) in cardinal)
        {
            d[w] = (v, p, NumberKind.Cardinal);
            foreach (string end in (string[])["de", "ste"])
            {
                d.TryAdd(w + end, (v, p, NumberKind.Ordinal));
                d.TryAdd(w + end + "s", null);
            }
        }
        d["eerste"] = (1, Part.Unit, NumberKind.Ordinal);
        d["derde"] = (3, Part.Unit, NumberKind.Ordinal);
        d["derdes"] = null;
        d["honderde"] = (100, Part.Hundred, NumberKind.Plural);
        d["duisende"] = (1000, Part.Thousand, NumberKind.Plural);
        return d;
    }

    readonly Dictionary<(long, NumberKind), List<(int Start, int Length)>> spans = [];
    readonly Dictionary<int, (int Length, long Value, NumberKind Kind)> byStart = [];
    readonly Dictionary<(long, NumberKind), string[]> spellings = [];   // commonest first

    public NumberIndex(string folded)
    {
        var seen = new Dictionary<(long, NumberKind), Dictionary<string, int>>();
        int i = 0;
        while (i < folded.Length)
        {
            if (!char.IsLetter(folded[i])) { i++; continue; }
            // A run: letters, joined by single hyphens.
            int start = i;
            var parts = new List<(int Start, int End)>();
            while (true)
            {
                int s = i;
                while (i < folded.Length && char.IsLetter(folded[i])) i++;
                parts.Add((s, i));
                if (i + 1 < folded.Length && folded[i] == '-' && char.IsLetter(folded[i + 1])) i++;
                else break;
            }
            var pieces = parts.Select(p => Split(folded[p.Start..p.End])).ToList();
            if (pieces.All(p => p is not null))
            {
                if (Value([.. pieces.SelectMany(p => p!)]) is { } n) Add(start, i - start, n);
            }
            else
                for (int k = 0; k < parts.Count; k++)
                    if (pieces[k] is { } one && Value(one) is { } n) Add(parts[k].Start, parts[k].End - parts[k].Start, n);
        }
        foreach (var (key, forms) in seen) spellings[key] = [.. forms.OrderByDescending(f => f.Value).Select(f => f.Key)];

        void Add(int start, int length, (long Value, NumberKind Kind) n)
        {
            if (!spans.TryGetValue(n, out var l)) spans[n] = l = [];
            l.Add((start, length));
            byStart[start] = (length, n.Value, n.Kind);
            if (!seen.TryGetValue(n, out var f)) seen[n] = f = [];
            string w = folded.Substring(start, length);
            f[w] = f.GetValueOrDefault(w) + 1;
        }
    }

    // A word as number words, longest first ("seshonderden": ses, honderd, en); null if it is not made of them.
    static List<(long Value, Part Part, NumberKind Kind)?>? Split(string word)
    {
        var l = new List<(long, Part, NumberKind)?>();
        int i = 0;
        while (i < word.Length)
        {
            int len = word.Length - i;
            while (len > 0 && !Pieces.ContainsKey(word.Substring(i, len))) len--;
            if (len == 0) return null;
            l.Add(Pieces[word.Substring(i, len)]);
            i += len;
        }
        return l;
    }

    // The value of number words in order: [[unit] honderd] [en] [unit [en ten] | ten], optionally followed by duisend
    // and another such group ("seshonderd-en-drieduisend-vyfhonderd-en-vyftig" 603,550). Only the last word may be an
    // ordinal or plural; a fraction's denominator, or words left over, make no number.
    static (long, NumberKind)? Value(List<(long Value, Part Part, NumberKind Kind)?> w)
    {
        if (w.Any(x => x is null)) return null;
        var p = w.Select(x => x!.Value).ToList();
        if (p.SkipLast(1).Any(x => x.Kind != NumberKind.Cardinal)) return null;
        if (p is [{ Part: Part.Million } m]) return (m.Value, m.Kind);
        int i = 0;
        bool Is(Part part) => i < p.Count && p[i].Part == part;
        long Group()
        {
            long h = -1, s = -1;
            if (Is(Part.Unit) && i + 1 < p.Count && p[i + 1].Part == Part.Hundred) { h = p[i].Value * 100; i += 2; }
            else if (Is(Part.Hundred)) { h = 100; i++; }
            int before = i;
            if (h >= 0 && Is(Part.And)) i++;
            if (Is(Part.Unit))
            {
                s = p[i++].Value;
                if (Is(Part.And) && i + 1 < p.Count && p[i + 1].Part == Part.Ten) { s += p[i + 1].Value; i += 2; }
            }
            else if (Is(Part.Ten)) s = p[i++].Value;
            if (s < 0) i = before;   // a lone "en" after honderd belongs to nothing: left over
            return h < 0 && s < 0 ? -1 : Math.Max(h, 0) + Math.Max(s, 0);
        }
        long total = Group();
        if (Is(Part.Thousand))
        {
            total = Math.Max(total, 1) * 1000;
            i++;
            if (Is(Part.And)) i++;
            total += Math.Max(Group(), 0);
        }
        return i == p.Count && total > 0 ? (total, p[^1].Kind) : null;
    }

    [GeneratedRegex(@"^([0-9]{1,15})(ste|de|e)?$")]
    private static partial Regex TypedRegex();

    /// <summary>Whether a typed word is a number in digits: "99", "3de", "1ste", "10e", "1000de".</summary>
    public static bool IsTyped(string word) => TypedRegex().IsMatch(word.ToLowerInvariant());

    /// <summary>A typed number's value and kind: plain digits a cardinal; -ste, -e and -de an ordinal, except -de where
    /// the AOV has that plural ("100de" honderde, "1000de" duisende, "10000de" tienduisende).</summary>
    public (long, NumberKind)? Key(string word)
    {
        var m = TypedRegex().Match(word.ToLowerInvariant());
        if (!m.Success) return null;
        long v = long.Parse(m.Groups[1].Value);
        string end = m.Groups[2].Value;
        if (end == "") return (v, NumberKind.Cardinal);
        return end == "de" && spans.ContainsKey((v, NumberKind.Plural)) ? (v, NumberKind.Plural) : (v, NumberKind.Ordinal);
    }

    /// <summary>Where a number occurs (start in the text, length), in text order; empty if the AOV doesn't have it.</summary>
    public IReadOnlyList<(int Start, int Length)> Spans((long, NumberKind) key) =>
        spans.TryGetValue(key, out var l) ? l : [];

    /// <summary>The number's spellings, folded, commonest first (99: "negen-en-negentig", "nege-en-negentig"); empty if absent.</summary>
    public string[] Spellings((long, NumberKind) key) => spellings.GetValueOrDefault(key) ?? [];

    /// <summary>Whether a whole number of this value starts at start and is length long.</summary>
    public bool IsWhole(int start, int length, (long Value, NumberKind Kind) key) =>
        byStart.TryGetValue(start, out var n) && n.Length == length && (n.Value, n.Kind) == key;
}
