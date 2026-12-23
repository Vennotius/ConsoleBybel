namespace LeesBybel;

// The search's scores and settings, as CrossReferences.org's Bible search has them.

public static class Scores
{
    public const int WholeExact = 100;   // whole word, diacritics as typed
    public const int WholeFolded = 70;   // whole word, diacritics differ
    public const int SubExact = 40;      // substring, diacritics as typed
    public const int SubFolded = 25;     // substring, diacritics differ
    public const int CaseBonus = 5;      // exact case, only for terms containing a CaseWords word
    public const int NearBonus = 50;     // the query words a verse has close together (whole words, any order)
    public const int NearGap = 2;        // at most this many other words between neighbouring query words
    public const double NearCurve = 2.8;   // a group of n steps scores (b^n - 1) / (b - 1) pairs
    public const double NearAgainst = 0.67; // a step against the typed order counts this share of a step
    public const double NearCap = 6;     // the groups together count at most this many pairs
    // Punctuation between typed words: light , : ; — ( ) „ ”,
    // heavy . ? ! (Mark). A phrase's hit (the phrase bonus, a quoted phrase) is × PhraseLight or × PhraseHeavy for each
    // gap between its words that holds a mark; a near group × NearLight for each such light gap (a heavy one ends it).
    public const double PhraseLight = 0.9;
    public const double PhraseHeavy = 0.7;
    public const double NearLight = 0.9;
    public const double WeightFloor = 0.3;   // the commonest word still weighs this much (rarest = 1)
    public const double MinCoverage = 0.5;   // a partial match must cover this share of the query's weight
    // Equal scores: blend70: the average of in70 (70% the in percentile, 30% the out) and the
    // percentile of the links among the results. "none" = Bible order.
    public const string Tiebreak = "blend70";
    // span=pair: a pair whose verses hold the typed words against the typed order (a word only the first verse
    // has typed after a word only the second has) loses up to 1 - this share of its score, in proportion to the
    // share of such cross pairs.
    public const double PairOrderFloor = 0.85;
    // Mark colours: each typed word gets one of Shades colours by its weight rank in the query;
    // a word weighing under GreyUnder (or past the last colour) is grey.
    public const int Shades = 6;
    public const double GreyUnder = 0.45;

    // Word forms (books/forms.txt): a typed word also finds its
    // listed forms (and a typed form its base) as whole words, scored by relation, always under the exact word.
    // Relations not listed here (false_friend) are not used.
    public static readonly Dictionary<string, int> FormScores = new()
    {
        ["plural"] = 40, ["adj_inflected"] = 40, ["short_form"] = 90,
        ["comparative"] = 40, ["superlative"] = 40, ["diminutive"] = 40,
        ["verb_form"] = 40,   // irregular verbs only: sterf/sterwe, vergeld/vergelde
    };
    // moenie = moet ... nie: the same expression, like hul/hulle. Typed moenie finds "moet dan nie"
    // (AllMoetNie); typed moet finds moenie if nie is typed too (nie finds it itself, inside the word).
    public const int Moenie = 90;
    // Related words (books/related.txt): scored like a form, but a hit counts only inside a
    // group with a whole-word match of another query word (at most NearGap words between, no . ? ! ; between).
    public static readonly Dictionary<string, int> RelatedScores = new() { ["related"] = 40 };

    // Words where case carries meaning (HERE vs Here, Hy vs hy, God vs god ...).
    public static readonly HashSet<string> CaseWords =
        new(StringComparer.OrdinalIgnoreCase) { "HERE", "Hy", "Hom", "God", "Gees", "Geeste",
            "Ek", "My", "U", "Myself", "Uself", "Naam", "Heilige", "Koning", "Engel", "Lam" };
}
