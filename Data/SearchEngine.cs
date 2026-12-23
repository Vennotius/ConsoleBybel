using System.Runtime.InteropServices;

namespace LeesBybel;

// The engine of CrossReferences.org's Bible search, cut to what this program uses. Its settings are in Scores.

// IsPhraseBonus: the whole unquoted query as a phrase; not required to match, adds its score when it does.
// IsNearBonus: not searched; adds NearBonus when the query words a verse has are close together (see IsNear).
// Must (+): only verses with it. Not (-): no verse with it. Exact (=): whole words only, no forms or related words.
// AsTyped (==): Exact, and case and diacritics as typed (' stands for the text's ’); searched in the text itself, not folded.
// A * in the text (lewe*, *heid, ge*nes, "God van Abra*m") stands for any letters of one word: Exact, every word whole
// with its stars filled in. A hit scores as a whole word.
// Either (vrees | bang): the words or phrases of which any one will do; together they count as one word.
public sealed record Term(string Text, bool IsPhrase, bool IsPhraseBonus = false, bool IsNearBonus = false,
    bool Must = false, bool Not = false, bool Exact = false, bool AsTyped = false,
    List<Term>? Either = null);

public sealed record TermInfo(string Text, string Folded, bool IsPhrase, bool IsPhraseBonus, bool IsNearBonus,
    bool CaseListed,
    int RawHits, int WholeWordHits, int Verses, double Weight = 1);

// Kind: Word (the typed word, whole or part), Form (books/forms.txt) or Related (books/related.txt).
public readonly record struct MatchInfo(int Term, int Start, int Length, bool WholeWord, bool DiacriticsExact,
    bool CaseExact, int Score, MatchKind Kind = MatchKind.Word);

public enum MatchKind : byte { Word, Form, Related }

// A result: verse V, or the pair V, V + 1 (Text = both verses, joined by '\n').
// Full: it has every typed word.
public sealed record ResultItem(int V, bool Pair, string Text, List<MatchInfo> Matches, bool Full);

// One mark in a result's text (Spans below).
public readonly record struct Span(int Start, int Length, bool WholeWord, bool DiacriticsExact, bool CaseExact, int? Shade, MatchKind Kind);

public static class SearchEngine
{
    /// <summary>Words separated by spaces; "quoted text" (straight or curly quotes) is one phrase term. Before either:
    /// + must be in the verse, - must not, = exactly this, == case and diacritics too (see Term; += and -= combine).
    /// lewe* starts like this, *heid ends like this, ge*nes does both. | joins the
    /// words or phrases left and right of it into one term (see Term.Either; + or - before the first covers it).
    /// A symbol alone is skipped.</summary>
    public static List<Term> Parse(string q)
    {
        static bool IsQuote(char ch) => ch is '"' or '“' or '”' or '„';
        var terms = new List<Term>();
        bool join = false;   // a | stands before this term
        void Add(Term t)
        {
            if (join) terms[^1] = Joined(terms[^1], t);
            else terms.Add(t);
            join = false;
        }
        int i = 0;
        while (i < q.Length)
        {
            if (char.IsWhiteSpace(q[i])) { i++; continue; }
            if (q[i] == '|') { join = terms.Count > 0; i++; continue; }
            bool must = false, not = false;
            int equals = 0;
            for (; i < q.Length && q[i] is ('+' or '-' or '='); i++)
            {
                must |= q[i] == '+';
                not |= q[i] == '-';
                if (q[i] == '=') equals++;
            }
            bool exact = equals > 0, asTyped = equals > 1;
            if (i == q.Length || char.IsWhiteSpace(q[i]) || q[i] == '|') continue;
            if (IsQuote(q[i]))
            {
                int end = i + 1;
                while (end < q.Length && !IsQuote(q[end])) end++;
                string p = string.Join(' ', q[(i + 1)..end].Split(' ',
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                if (p.Length > 0) Add(new Term(p, true, Must: must, Not: not, Exact: exact || p.Contains('*'), AsTyped: asTyped));
                i = end + 1;
            }
            else
            {
                int end = i;
                while (end < q.Length && !char.IsWhiteSpace(q[end]) && !IsQuote(q[end]) && q[end] != '|') end++;
                string word = q[i..end];
                if (word.Any(ch => ch != '*')) Add(new Term(word, false, Must: must, Not: not, Exact: exact || word.Contains('*'), AsTyped: asTyped));
                i = end;
            }
        }
        return terms;
    }

    // + or - is the first one's.
    static Term Joined(Term a, Term b) => new(a.Text + " | " + b.Text, a.IsPhrase || b.IsPhrase, Must: a.Must, Not: a.Not,
        Either: [.. a.Either ?? [a], b]);

    sealed class Acc(int termCount)
    {
        public readonly int[] Best = new int[termCount];
        public readonly List<MatchInfo> Matches = [];
        public List<MatchInfo>? Related;   // related-word hits, kept only if near another word's match (KeepRelated)

        // A hit that counts: its term's best score in the verse, and the match.
        public void Add(MatchInfo m)
        {
            Best[m.Term] = Math.Max(Best[m.Term], m.Score);
            Matches.Add(m);
        }
    }

    // Rarity-weighted: words are weighed by rarity; a verse missing some words stays if it covers Scores.MinCoverage
    //   of the query's weight, ordered by score among the full matches. Rank B (TermScores).
    // canonical: equal scores in Bible order, not by blend70 (the average of the In70 percentile, 70% In and 30% Out,
    //   and the percentile of the verse's cross-reference links to the other results).
    // books: only results from these books (null or empty: all). Scores and order are those of the whole list.
    //   Whether pairs are needed is decided within the books, so they can hold pairs the
    //   unfiltered list lacks.
    public static (List<TermInfo> Terms, List<ResultItem> Results) Search(Corpus c, string q, bool canonical,
        IReadOnlySet<int>? books = null)
    {
        var query = Prepare(q);
        var (acc, infos, cross) = Scan(c, query);
        var weights = Weigh(c, query, infos);
        var hits = ScoreVerses(c, query, acc, weights);
        bool Chosen(Hit h) => books is not { Count: > 0 } || books.Contains(c.Verses[h.V].BookId);
        if (weights.Total > 0 && !hits.Any(h => h.Cov == 1 && Chosen(h)))
            hits.AddRange(ScorePairs(c, query, acc, cross, weights, infos));
        DropPairs(hits, Chosen);
        if (!canonical) Blend70(c, hits);
        Order(hits);
        return (infos, Results(c, query, ShowOnce(hits).Where(Chosen)));
    }

    // What the phases share. Terms: the typed terms (the first Words), then the bonus terms; Excluded: the - terms.
    // First[t]: the earlier term equal to t (searched once), or t. PhraseSteps[t]: a quoted phrase's words - 1.
    // NearIdx: the near bonus term, or -1.
    sealed record Query(List<Term> Terms, List<Term> Excluded, int Words, int[] First, int[] PhraseSteps, int NearIdx);

    // What the scan found: each verse's hits (Acc), each term's counts (Infos), and the phrase-bonus hits
    // running over a verse break, by the verse they start in (Cross).
    sealed record Scanned(Dictionary<int, Acc> Acc, List<TermInfo> Infos, Dictionary<int, List<MatchInfo>> Cross);

    // Each term's weight (W), the typed terms' sum (Total), and how often each word was typed (Typed).
    sealed record Weighed(double[] W, double Total, int[] Typed);

    // A result: a verse, or (Pair) the verses V and V + 1. Tb: its tiebreak (Blend70; 0: none).
    readonly record struct Hit(int V, Acc A, double Score, double Cov, bool Pair, double Tb = 0);

    static Query Prepare(string q)
    {
        var parsed = Parse(q);
        var terms = parsed.Where(t => !t.Not).ToList();
        int words = terms.Count;   // the typed terms; bonus terms follow
        // A quoted phrase scores as its words: on its own, a phrase of k words counts k hits (at
        // the phrase's weight) and starts a near group with k - 1 steps, as k words side by side would. A phrase in a
        // group ("die Here"|God) stays one block: the group is one place, its hit one hit, one word in a near group.
        // A query with a quoted phrase gets the near bonus in full; no phrase bonus then.
        bool noPhrase = terms.All(t => !t.IsPhrase);
        var phraseSteps = new int[terms.Count];
        for (int t = 0; t < words; t++)
            if (terms[t].IsPhrase && terms[t].Either is null)
                phraseSteps[t] = terms[t].Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length - 1;
        if (words >= 2)
        {
            if (noPhrase && terms.All(t => t.Either is null))
                terms.Add(new Term(string.Join(' ', terms.Select(t => t.Text)), true, IsPhraseBonus: true,
                    Exact: terms.Any(t => t.Text.Contains('*'))));
            terms.Add(new Term("(gaps, order)", false, IsNearBonus: true));
        }
        // A typed term equal to an earlier one finds the same matches: it is searched once (first[t] = that term).
        var first = new int[terms.Count];
        for (int t = 0; t < terms.Count; t++)
        {
            first[t] = t;
            if (t < words)
                for (int u = 0; u < t; u++)
                    if (terms[u] with { Must = terms[t].Must } == terms[t]) { first[t] = u; break; }
        }
        return new Query(terms, parsed.Where(t => t.Not).ToList(), words, first, phraseSteps,
            terms.FindIndex(t => t.IsNearBonus));
    }

    static Scanned Scan(Corpus c, Query query)
    {
        var terms = new List<Term>(query.Terms);
        int words = query.Words;
        int[] first = query.First;
        var cross = new Dictionary<int, List<MatchInfo>>();
        var acc = new Dictionary<int, Acc>();
        var infos = new List<TermInfo>();
        int[] starts = c.Starts;
        // The excluded terms (-) are searched last; their hits only say which verses go.
        int kept = terms.Count;
        terms.AddRange(query.Excluded);
        var excluded = new List<(int V, MatchInfo M)>();
        var buf = new List<(int V, MatchInfo M)>();   // the kept terms' hits, in term order
        var seen = new int[c.Verses.Length];          // the last term (+ 1) that hit each verse
        for (int t = 0; t < terms.Count; t++)
        {
            if (terms[t].IsNearBonus) continue;
            if (t < kept && first[t] != t) { infos.Add(infos[first[t]]); continue; }
            var info = ScanTerm(t);
            if (t >= kept) continue;
            infos.Add(info);
        }
        TermInfo ScanTerm(int t)
        {
            var into = t < kept ? buf : excluded;
            string term = terms[t].Text;
            int raw = 0, whole = 0, verses = 0;
            bool anyCaseListed = false;
            List<Term> ones = terms[t].Either ?? [terms[t]];
            foreach (var one in ones)
            {
                var pt = Spell(c, one);
                anyCaseListed |= pt.CaseListed;
                string[] fw = pt.Folded;
                int[] at = new int[fw.Length];
                int v = 0, lastWord = -1;

                if (pt.Indexed)
                {
                    var (hits, r, _, _) = HitsOfWord(c, pt);
                    raw += r;
                    foreach (int h in hits)
                    {
                        at[0] = h >> 1;
                        Record(at[0], fw[0].Length, (h & 1) == 1);
                    }
                }
                else if (pt.Number is { } nk)
                    foreach (var (s, len) in c.Numbers.Spans(nk))
                    {
                        raw++;
                        at[0] = s;
                        Record(s, len, true);
                    }
                else
                    raw += Find(c, pt, at, 0, pt.Searched.Length, ref lastWord, Record);

                // A hit that counts: graded, and collected with its verse (at holds where each word starts).
                void Record(int p, int len, bool ww)
                {
                    if (ww) whole++;
                    var (score, dia, cse) = Grade(c, pt, at, ww);
                    v = VerseFrom(starts, v, p);
                    if (pt.Crossing && v + 1 < starts.Length && p + len > starts[v + 1])
                    {
                        // Over a break: kept for the pair v, v+1 only if it ends in v+1 and both are one chapter.
                        if ((v + 2 >= starts.Length || p + len < starts[v + 2]) && SameChapter(c, v))
                        {
                            if (!cross.TryGetValue(v, out var cl)) cross[v] = cl = [];
                            cl.Add(new MatchInfo(t, p - starts[v], len, ww, dia, cse, score));
                        }
                        return;
                    }
                    if (seen[v] != t + 1) { seen[v] = t + 1; verses++; }
                    into.Add((v, new MatchInfo(t, p - starts[v], len, ww, dia, cse, score)));
                }
            }
            // After all the words, so Verses counts the words themselves.
            foreach (var one in ones)
            {
                if (one.IsPhrase || one.Exact) continue;
                string f = Fold.Apply(one.Text);
                if (c.Forms.TryGetValue(f, out var related))
                    foreach (var (form, score) in related) ScanForm(c, form, score, t, into);
                if (t < kept && f == "moenie")
                    foreach (var (v, start, length) in c.MoetNie)
                        into.Add((v, new MatchInfo(t, start, length, true, true, false, Scores.Moenie, Kind: MatchKind.Form)));
                if (t < kept && f == "moet" && NieTyped(terms, words)) ScanForm(c, "moenie", Scores.Moenie, t, into);
                if (t < kept && c.Related.TryGetValue(f, out var near))
                    foreach (var (r, score) in near) ScanForm(c, r, score, t, into, related: true);
            }
            return new TermInfo(term, Fold.Apply(term), terms[t].IsPhrase, terms[t].IsPhraseBonus, false, anyCaseListed, raw, whole, verses);
        }
        terms.RemoveRange(kept, terms.Count - kept);
        RecordHits(buf, acc, terms.Count);
        foreach (var (v, _) in excluded) acc.Remove(v);   // so no pair holds them either
        KeepRelated(c, acc, words);
        // The copies take their first's best scores.
        bool copies = false;
        for (int t = 0; t < words; t++) copies |= first[t] != t;
        if (copies)
            foreach (var a in acc.Values)
                for (int t = 0; t < words; t++) a.Best[t] = a.Best[first[t]];

        // The near bonus is checked when scoring, only for the verses that pass coverage.
        if (query.NearIdx >= 0)
            infos.Add(new TermInfo(terms[query.NearIdx].Text, "", false, false, true, false, 0, 0, 0));
        return new Scanned(acc, infos, cross);
    }

    // What one term (or one side of an either, a | b) looks for, worked out before its hits are walked. Typed: its
    // words as typed; Folded: as searched; Searched: the folded text, or the text itself for ==.
    sealed record Pattern(Term One, string[] Typed, string[] Folded, string Searched, List<StarWord> Starred, int Lead,
        int Trail, (long, NumberKind)? Number, List<(int From, int To, (long, NumberKind) Key)>? Numbers, bool CaseListed,
        bool Crossing, HashSet<string>? OnlyFirst, HashSet<string>? OnlyLast,
        Dictionary<string, int>.AlternateLookup<ReadOnlySpan<char>>? Marks)
    {
        public bool Stars => Starred.Count > 0;
        // One plain word of letters and digits: its hits come from the word index (HitsOfWord).
        public bool Indexed => !Stars && Folded.Length == 1 && !One.AsTyped && !One.Exact && !Crossing && Number is null && Numbers is null
            && Folded[0].All(char.IsLetterOrDigit);
        // Whether a word holding the first or last word is listed, worked out once per distinct word.
        public readonly Dictionary<string, bool> ListedFirst = [], ListedLast = [];
    }

    static Pattern Spell(Corpus c, Term one)
    {
        string text = one.Text;
        // A phrase is matched word by word, skipping punctuation between them; a single word as typed.
        // With a *, the words' pieces (ge*nes: ge, nes), in one list.
        int lead = 0, trail = 0;
        var starred = text.Contains('*') ? Starred(text, out lead, out trail) : [];
        bool stars = starred.Count > 0;
        string[] tw = stars ? [.. starred.SelectMany(x => x.Pieces)]
            : one.IsPhrase && Words(text) is { Length: > 0 } ws ? ws : [text];
        // A number (digits) alone: the whole numbers of that value (Numbers.cs). In a phrase: its commonest
        // spelling, word by word, and the words matched must be one whole number of that value.
        var number = !one.IsPhrase && !stars ? c.Numbers.Key(text) : null;
        List<(int From, int To, (long, NumberKind) Key)>? numbers = null;
        if (one.IsPhrase && !stars && tw.Any(NumberIndex.IsTyped))
        {
            var spelt = new List<string>();
            numbers = [];
            foreach (string w in tw)
                if (c.Numbers.Key(w) is { } k && c.Numbers.Spellings(k) is [var sp, ..])
                {
                    var sw = Words(sp);
                    numbers.Add((spelt.Count, spelt.Count + sw.Length - 1, k));
                    spelt.AddRange(sw);
                }
                else spelt.Add(w);
            tw = [.. spelt];
        }
        // As typed (==): the words themselves, searched in the text itself (as long as the folded text).
        string searched = one.AsTyped ? c.Text : c.Folded;
        string[] fw = [.. tw.Select(x => one.AsTyped ? x.Replace('\'', '’').Replace('‘', '’') : Fold.Apply(x))];
        // Whole words only (null: any hit counts); a hit inside a listed word still counts. A phrase: its first
        // word at the start, its last at the end ("al nie vrees" not in "sal nie vrees").
        // An exact term (=, *) sets its own ends and uses no lists.
        HashSet<string>? onlyFirst = one.Exact ? null : OnlyFor(fw[0]), onlyLast = one.Exact ? null : OnlyFor(fw[^1]);
        // One hit per word ("almal": one al), the first unless a bracketed entry names another ("geen[een]").
        var marks = (one.Exact ? null : WholeWord.MarkAt.GetValueOrDefault(fw[0]))?.GetAlternateLookup<ReadOnlySpan<char>>();
        return new Pattern(one, tw, fw, searched, starred, lead, trail, number, numbers, tw.Any(Scores.CaseWords.Contains),
            one.IsPhraseBonus, onlyFirst, onlyLast, marks);
    }

    // Do the words stand at p: each after the one before (Follow, FollowStarred), and the words of a spelt-out number
    // in a phrase are one whole number of its value. Fills at with where each word starts.
    // A loop, not All: a lambda here would capture the parameters, an allocation on every call.
    static bool Stands(Corpus c, Pattern pt, int p, int[] at)
    {
        if (!(pt.Stars ? FollowStarred(pt.Searched, p, pt.Starred, pt.Folded, at, pt.Crossing) : Follow(pt.Searched, p, pt.Folded, at, pt.Crossing)))
            return false;
        if (pt.Numbers is { } numbers)
            foreach (var n in numbers)
                if (!c.Numbers.IsWhole(at[n.From], at[n.To] + pt.Folded[n.To].Length - at[n.From], n.Key)) return false;
        return true;
    }

    // Does the hit at p count: an exact term's ends are word ends (or starred open); a lone * finds its word; a hit
    // inside a word only where the lists allow it, and once per word (lastWord: the start of the last such word).
    // p, len: the hit, widened by a lone *; ww: a whole word (an exact term counts as one).
    static bool Counts(Corpus c, Pattern pt, int[] at, ref int p, out int len, ref int lastWord, out bool ww)
    {
        len = at[^1] + pt.Folded[^1].Length - p;
        bool startOk = IsBoundary(c.Text, p - 1), endOk = IsBoundary(c.Text, p + len);
        ww = startOk && endOk;
        if (pt.One.Exact && !((startOk || pt.Stars && pt.Starred[0].OpenStart) && (endOk || pt.Stars && pt.Starred[^1].OpenEnd))) return false;
        if (pt.Lead + pt.Trail > 0 && !Widen(pt.Searched, ref p, ref len, pt.Lead, pt.Trail, pt.Crossing)) return false;
        if (!startOk && pt.OnlyFirst is not null && !Allowed(c, p, pt.OnlyFirst, pt.ListedFirst)) return false;
        if (!endOk && pt.OnlyLast is not null && !Allowed(c, at[^1], pt.OnlyLast, pt.ListedLast)) return false;
        if (!ww)
        {
            int w0 = p;
            while (!IsBoundary(c.Text, w0 - 1)) w0--;
            if (w0 == lastWord) return false;
            if (pt.Marks is { } mk && mk.TryGetValue(WordAt(c, p), out int off) && p - w0 != off) return false;
            lastWord = w0;
        }
        ww |= pt.One.Exact;
        return true;
    }

    // How good a hit is: a whole word or not, its diacritics as typed (dia) or not, plus a listed word in its case as
    // typed (cse); a phrase's less for the marks between its words (Scores.PhraseLight, PhraseHeavy). at: where each
    // word starts.
    static (int Score, bool Dia, bool Cse) Grade(Corpus c, Pattern pt, int[] at, bool ww)
    {
        string[] tw = pt.Typed;
        bool dia = true;
        for (int k = 0; k < tw.Length && dia && pt.Number is null; k++) dia = SameIgnoringCase(c.Text.AsSpan(at[k], tw[k].Length), tw[k]);
        bool cse = pt.CaseListed && dia && ListedWordsCaseExact(c.Text, at, tw);
        int score = (ww ? (dia ? Scores.WholeExact : Scores.WholeFolded) : (dia ? Scores.SubExact : Scores.SubFolded))
                    + (cse ? Scores.CaseBonus : 0);
        double f = 1;
        for (int k = 1; k < at.Length; k++)
        {
            int end = at[k - 1] + pt.Folded[k - 1].Length;
            f *= Mark(c.Text.AsSpan(end, at[k] - end)) switch { 2 => Scores.PhraseHeavy, 1 => Scores.PhraseLight, _ => 1 };
        }
        if (f < 1) score = (int)Math.Round(score * f);
        return (score, dia, cse);
    }

    // The marks between two typed words, a gap counting as its heaviest once ("liefde.)" heavy): 2 heavy (. ? !),
    // 1 light (, : ; — ( ) „ ”), 0 none. Not a mark: a hyphen inside a word, the ’ of ’n, a verse break.
    static int Mark(ReadOnlySpan<char> gap) => gap.ContainsAny(".?!") ? 2 : gap.ContainsAny(",:;—()„”") ? 1 : 0;

    // Which verse the text position p is in, from verse v on (hits come in text order, so the verse only moves forward).
    static int VerseFrom(int[] starts, int v, int p)
    {
        while (v + 1 < starts.Length && starts[v + 1] <= p) v++;
        return v;
    }

    static Weighed Weigh(Corpus c, Query query, List<TermInfo> infos)
    {
        int words = query.Words;
        double[] w = Weights(infos, words, c.Verses.Length);
        for (int t = 0; t < infos.Count; t++) infos[t] = infos[t] with { Weight = Math.Round(w[t], 2) };
        // How often each word was typed ("EK IS WAT EK IS": EK and IS twice); the copies find the same occurrences.
        int[] typed = infos.Select((i, t) => t < words ? infos.Take(words).Count(u => u.Folded == i.Folded) : 1).ToArray();
        return new Weighed(w, w.Take(words).Sum(), typed);
    }

    static bool HasMust(Query query, Acc a)
    {
        for (int t = 0; t < query.Words; t++) if (query.Terms[t].Must && a.Best[t] == 0) return false;
        return true;
    }

    static List<Hit> ScoreVerses(Corpus c, Query query, Dictionary<int, Acc> acc, Weighed weights)
    {
        int words = query.Words;
        double[] w = weights.W;
        var gapBuf = new List<(int Start, int End, int Term)>();
        var hits = new List<Hit>();
        foreach (var (v, a) in acc)
        {
            double cov = weights.Total > 0 ? Coverage(a.Best, w, words, weights.Total) : 1;
            if (!HasMust(query, a)) continue;
            if (cov < Scores.MinCoverage) continue;
            double score = ScoreText(c.VerseText(v), a.Matches, query, weights, gapBuf);
            hits.Add(new Hit(v, a, score, cov, false));
        }
        return hits;
    }

    // A text's score (a verse, or a pair's two verses): each term's best hits (TermScores), a quoted phrase as its
    // words, the near bonus, each term times its weight, the pair's order factor (of) and its chance (by term),
    // rounded to 0.1; then the sum, rounded to 0.1.
    static double ScoreText(string text, List<MatchInfo> matches, Query query, Weighed weights,
        List<(int Start, int End, int Term)> gapBuf, double of = 1, double[]? chance = null)
    {
        int words = query.Words, nearIdx = query.NearIdx;
        var ts = TermScores(matches, query.Terms.Count, weights.Typed, query.First, words);
        for (int t = 0; t < words; t++) ts[t] *= 1 + query.PhraseSteps[t];
        if (nearIdx >= 0) ts[nearIdx] = GapScore(text, matches, words, gapBuf, weights.W, query.PhraseSteps);
        for (int t = 0; t < ts.Length; t++)
        {
            ts[t] *= weights.W[t] * of;
            if (chance is not null) ts[t] *= chance[t];
            ts[t] = Math.Round(ts[t], 1);
        }
        return Math.Round(ts.Sum(), 1);
    }

    // When no verse (of the chosen books) has every typed word: two neighbouring verses of one chapter are scored as one text
    // (verse n, '\n', verse n+1), the phrase and near bonus running over the break. Like a verse, a pair may miss
    // words (coverage >= MinCoverage); each verse adds a typed word the other lacks.
    static List<Hit> ScorePairs(Corpus c, Query query, Dictionary<int, Acc> acc, Dictionary<int, List<MatchInfo>> cross,
        Weighed weights, List<TermInfo> infos)
    {
        int words = query.Words, termCount = query.Terms.Count;
        double[] w = weights.W;
        double totalW = weights.Total;
        var gapBuf = new List<(int Start, int End, int Term)>();
        var hits = new List<Hit>();
        foreach (var (v, a) in acc.ToList())
        {
            if (!acc.TryGetValue(v + 1, out var b) || !SameChapter(c, v)) continue;
            var m = new Acc(termCount);
            for (int t = 0; t < termCount; t++) m.Best[t] = Math.Max(a.Best[t], b.Best[t]);
            double pc = Coverage(m.Best, w, words, totalW);
            if (pc < Scores.MinCoverage || !HasMust(query, m) || !Adds(a, b, words) || !Adds(b, a, words)) continue;
            int off = c.Starts[v + 1] - c.Starts[v];
            m.Matches.AddRange(a.Matches);
            m.Matches.AddRange(b.Matches.Select(x => x with { Start = x.Start + off }));
            if (cross.TryGetValue(v, out var cl))
                foreach (var x in cl) m.Add(x);
            m.Matches.Sort((x, y) => x.Term != y.Term ? x.Term.CompareTo(y.Term) : x.Start.CompareTo(y.Start));
            // Chance: a word only the weaker verse has counts only as far as
            // it is unlikely to be in a neighbouring verse by chance (1 - share of verses holding it).
            bool aBetter = Coverage(a.Best, w, words, totalW) >= Coverage(b.Best, w, words, totalW);
            var chance = new double[termCount];
            for (int t = 0; t < termCount; t++)
                chance[t] = t < words && (aBetter ? a.Best[t] == 0 : b.Best[t] == 0)
                    ? 1 - (double)infos[t].Verses / c.Verses.Length : 1;
            double score = ScoreText(PairText(c, v), m.Matches, query, weights, gapBuf,
                PairOrderFactor(a, b, words, query.First), chance);
            hits.Add(new Hit(v, m, score, pc, true));
        }
        return hits;
    }

    // Coverage: a pair stays only if it covers more of the query than the best verse:
    // in the chosen books the best verse of those books, elsewhere the best of all.
    static void DropPairs(List<Hit> hits, Func<Hit, bool> chosen)
    {
        if (!hits.Any(h => h.Pair)) return;
        double Top(IEnumerable<Hit> of) => of.Where(h => !h.Pair).Select(h => h.Cov).DefaultIfEmpty().Max();
        double all = Top(hits), inChosen = Top(hits.Where(chosen));
        hits.RemoveAll(h => h.Pair && h.Cov <= (chosen(h) ? inChosen : all) + 1e-9);
    }

    // blend70, into each result's Tb: the average of its verse's In70 percentile and the percentile of its links to the
    // other results. Sized by the results, not the verses (two such arrays went to the large object heap each search).
    static void Blend70(Corpus c, List<Hit> hits)
    {
        // How many other results each result is linked to by a cross reference (either way). A verse that is two
        // results (alone, and a pair's first) counts its links twice.
        var times = new Dictionary<int, int>();   // results per verse
        foreach (var h in hits) times[h.V] = times.GetValueOrDefault(h.V) + 1;
        var setLinks = new int[hits.Count];
        for (int i = 0; i < hits.Count; i++)
        {
            foreach (int u in c.XrefLinks[hits[i].V]) if (times.ContainsKey(u)) setLinks[i]++;
            setLinks[i] *= times[hits[i].V];
        }
        // percentile of a verse's links among the results: the share of results with fewer
        var sorted = setLinks.Order().ToArray();
        var firstAt = new Dictionary<int, int>();
        for (int i = sorted.Length - 1; i >= 0; i--) firstAt[sorted[i]] = i;
        for (int i = 0; i < hits.Count; i++)
            hits[i] = hits[i] with { Tb = (c.XrefIn70[hits[i].V] + 100.0 * firstAt[setLinks[i]] / sorted.Length) / 2 };
    }

    // By score; equal scores by the tiebreak (Tb, better-referenced first; all 0 without one), then in Bible order.
    static void Order(List<Hit> hits) => hits.Sort((x, y) =>
    {
        int r = y.Score.CompareTo(x.Score);
        if (r == 0) r = y.Tb.CompareTo(x.Tb);
        return r != 0 ? r : x.V.CompareTo(y.V);
    });

    // A verse appears once, in the first result that holds it: a verse in a
    // pair is not listed again alone or in a lower pair.
    static List<Hit> ShowOnce(List<Hit> hits)
    {
        if (!hits.Any(h => h.Pair)) return hits;
        var shown = new HashSet<int>();
        return hits.Where(h => h.Pair ? !shown.Contains(h.V) && !shown.Contains(h.V + 1) && shown.Add(h.V) && shown.Add(h.V + 1)
                                      : shown.Add(h.V)).ToList();
    }

    static List<ResultItem> Results(Corpus c, Query query, IEnumerable<Hit> hits) =>
        hits.Select(x => new ResultItem(x.V, x.Pair, x.Pair ? PairText(c, x.V) : c.VerseText(x.V),
            WithCopies(x.A.Matches, query.First, query.Words),
            Enumerable.Range(0, query.Words).All(t => x.A.Best[t] > 0))).ToList();

    // A verse's matches in text order, each copy of a term listed too (equal starts in term order).
    static List<MatchInfo> WithCopies(List<MatchInfo> matches, int[] first, int words)
    {
        var all = new List<MatchInfo>(matches);
        for (int t = 0; t < words; t++)
            if (first[t] != t)
                foreach (var m in matches) if (m.Term == first[t]) all.Add(m with { Term = t });
        all.Sort((x, y) => x.Start != y.Start ? x.Start.CompareTo(y.Start) : x.Term.CompareTo(y.Term));
        return all;
    }

    // Rarer words weigh more. idf = ln(verses / verses the term hits), scaled so the rarest typed
    // word weighs 1 and a word in every verse weighs WeightFloor. A word with no hits weighs 0, so it doesn't
    // count against coverage. Bonus terms get the mean weight, keeping their proportion to the words.
    internal static double[] Weights(List<TermInfo> infos, int words, int verseCount)
    {
        var w = new double[infos.Count];
        var idf = infos.Take(words).Select(i => i.Verses > 0 ? Math.Log((double)verseCount / i.Verses) : 0).ToArray();
        double max = idf.DefaultIfEmpty().Max();   // no words typed (a query of only `""`): no results
        for (int t = 0; t < words; t++)
            w[t] = infos[t].Verses == 0 ? 0
                 : max > 0 ? Scores.WeightFloor + (1 - Scores.WeightFloor) * idf[t] / max : 1;
        double mean = w.Take(words).Where(x => x > 0).DefaultIfEmpty(1).Average();
        for (int t = words; t < w.Length; t++) w[t] = mean;
        return w;
    }

    // The share of the query's weight a verse has. A verse with every word has 1 (its score ranks it
    // among the others). In a partial match a word found only inside a longer word counts for SubExact/WholeExact
    // of its weight ("regsaak" is 0.4 of reg), so a fragment doesn't lift a verse above ones with whole words.
    // Diacritics don't count here: typing "oe" for oë is normal.
    internal static double Coverage(int[] best, double[] w, int words, double totalW)
    {
        bool all = true;
        for (int t = 0; t < words && all; t++) all = w[t] == 0 || best[t] > 0;
        if (all) return 1;
        double part = (double)Scores.SubExact / Scores.WholeExact, sum = 0;
        for (int t = 0; t < words; t++) sum += best[t] >= Scores.WholeFolded ? w[t] : best[t] > 0 ? w[t] * part : 0;
        return Math.Round(sum / totalW, 3);
    }

    // Occurrences of a term in a verse, best score first (rank B): a word typed n times
    // (typed[t] = n) gets its n best hits; hits beyond them add nothing. Whole-word and partial hits in one list, best first. The total is split over the n copies of the term.
    // A verse's matches come term by term (the search adds them so), so each term's are one run.
    internal static double[] TermScores(List<MatchInfo> matches, int termCount, int[] typed, int[] first, int words)
    {
        var result = new double[termCount];
        var span = CollectionsMarshal.AsSpan(matches);
        for (int i = 0; i < span.Length;)
        {
            int t = span[i].Term, j = i;
            while (j < span.Length && span[j].Term == t) j++;
            var ms = span[i..j];
            i = j;
            var s = new int[ms.Length];
            for (int k = 0; k < ms.Length; k++) s[k] = ms[k].Score;
            Array.Sort(s);
            int n = typed[t];
            double v = 0;
            for (int k = s.Length - 1; k >= Math.Max(0, s.Length - n); k--) v += s[k];
            v /= n;   // the copies share it: typed twice, found once = 100 + 0, so 50 each
            result[t] = Math.Round(v, 1);
        }
        for (int t = 0; t < words; t++) result[t] = result[first[t]];
        return result;
    }

    // Proximity by groups: a group is a run of query
    // words (whole words) with at most NearGap words between neighbours; a full stop, ? or ! ends it, and each gap with
    // a light mark (, : ; — ( ) „ ”) costs the group × NearLight. Each step
    // scores 1, 0.67, 0.33 for 0, 1, 2 words between; a step against the typed order counts NearAgainst
    // of that. A group of n steps scores (b^n - 1) / (b - 1), b = NearCurve: a pair 1, three words side by side
    // 1 + b, four 1 + b + b². The best group is taken first and its words used; then the best of the words left,
    // and so on. Each counts by its words' mean weight against the query's mean; the sum is at most NearCap pairs.
    // NearBonus × that. A group holds each word once: a word met again starts the group again after its earlier copy
    // ("Loof die HERE, want die HERE is goed" groups "die HERE is goed"). A quoted phrase of k words
    // on its own (phraseSteps[t] = k - 1) brings its k - 1 steps into the group it is in, or alone is a group.

    internal static double GapScore(string text, List<MatchInfo> matches, int words, List<(int Start, int End, int Term)> occ,
        double[] w, int[] phraseSteps)
    {
        occ.Clear();
        foreach (var m in matches)
            if (m.WholeWord && m.Term < words) occ.Add((m.Start, m.Start + m.Length, m.Term));
        occ.Sort((x, y) => x.Start != y.Start ? x.Start.CompareTo(y.Start) : x.Term.CompareTo(y.Term));
        // One occurrence per place: two typed terms can find the same word, or one inside the other ("Bet-El El").
        for (int i = 1; i < occ.Count; ) if (occ[i].Start < occ[i - 1].End) occ.RemoveAt(i); else i++;
        // Loops, not LINQ, and the lists made once: this runs for every verse scored.
        var used = new bool[words];
        var run = new List<(int Term, double Steps, int Light)>();   // each word of the group once, with the steps it brings
                                                                     // and whether a light mark stands before it (1, 0)
        var bestTerms = new List<int>();   // the best group's words (each once)
        double total = 0, steps = Scores.NearGap + 1, b = Scores.NearCurve;
        while (true)
        {
            double bestV = 0;
            run.Clear();
            bestTerms.Clear();
            int prev = -1;
            for (int i = 0; i < occ.Count; i++)
            {
                var o = occ[i];
                if (used[o.Term]) continue;
                double gap = prev < 0 ? steps : WordsBetween(text, occ[prev].End, o.Start);
                int mark = prev < 0 ? 0 : Mark(text.AsSpan(occ[prev].End, o.Start - occ[prev].End));
                if (mark == 2) gap = steps;
                double add = phraseSteps[o.Term];
                int light = 0;
                if (gap > Scores.NearGap) run.Clear();
                else
                {
                    // A word already in the group: the group starts again after its earlier copy.
                    int k = run.Count - 1;
                    while (k >= 0 && run[k].Term != o.Term) k--;
                    if (k >= 0)
                    {
                        run.RemoveRange(0, k + 1);
                        if (run.Count > 0) run[0] = (run[0].Term, phraseSteps[run[0].Term], 0);
                    }
                    double step = (steps - gap) / steps;
                    if (run.Count > 0)
                    {
                        add += o.Term < occ[prev].Term ? Scores.NearAgainst * step : step;
                        light = mark;
                    }
                }
                run.Add((o.Term, add, light));
                prev = i;
                double n = 0;
                int lights = 0;
                foreach (var x in run) { n += x.Steps; lights += x.Light; }
                double v = (Math.Pow(b, n) - 1) / (b - 1) * Math.Pow(Scores.NearLight, lights);
                if (v > bestV)
                {
                    bestV = v;
                    bestTerms.Clear();
                    foreach (var x in run) bestTerms.Add(x.Term);
                }
            }
            if (bestTerms.Count == 0) break;
            double sumW = 0;   // the group's mean weight
            foreach (int t in bestTerms) { sumW += w[t]; used[t] = true; }
            total += sumW / bestTerms.Count / w[words] * bestV;
        }
        return Scores.NearBonus * Math.Min(total, Scores.NearCap);
    }

    // The hits of pt between from and to that count, each passed to hit (p, len, whole word); at holds where each
    // word starts. Returns the raw hits (where the words stand, counting or not).
    static int Find(Corpus c, Pattern pt, int[] at, int from, int to, ref int lastWord, Action<int, int, bool> hit)
    {
        int raw = 0;
        for (int pos = from, p; (p = pt.Searched.IndexOf(pt.Folded[0], pos, to - pos, StringComparison.Ordinal)) >= 0;)
        {
            pos = p + 1;
            if (!Stands(c, pt, p, at)) continue;
            raw++;
            if (!Counts(c, pt, at, ref p, out int len, ref lastWord, out bool ww)) continue;
            hit(p, len, ww);
        }
        return raw;
    }

    // An indexed word's hits that count (position × 2, + 1 if a whole word), in text order, its raw count, and how many
    // of the hits are whole words and how many verses hold them, worked out from the words holding it (found in
    // Vocabulary).
    static (int[] Hits, int Raw, int Whole, int Verses) HitsOfWord(Corpus c, Pattern pt)
    {
        string w = pt.Folded[0], vocabulary = c.Vocabulary;
        int[] vs = c.VocabularyStarts;
        var holders = new List<(int Word, int Offset)>();
        for (int q = vocabulary.IndexOf(w, StringComparison.Ordinal); q >= 0; q = vocabulary.IndexOf(w, q + 1, StringComparison.Ordinal))
        {
            int k = Array.BinarySearch(vs, q);
            if (k < 0) k = ~k - 1;
            holders.Add((k, q - vs[k]));
        }
        return Collect(c, pt, holders);
    }

    // The hits of pt from the words holding it (each word's offsets in order). Whether such a hit counts depends only
    // on the word holding it, so it is worked out once per word (at its first place) and copied to its other places.
    static (int[] Hits, int Raw, int Whole, int Verses) Collect(Corpus c, Pattern pt, List<(int Word, int Offset)> holders)
    {
        var places = c.Words.Values;
        var found = new List<int>();
        var counting = new List<int>();   // offset in the word × 2, + 1 if a whole word
        int[] at = new int[1];
        int raw = 0, k = -1, n = 0, lastWord = -1, words = 0;
        foreach (var (hk, off) in holders)
        {
            if (hk != k)
            {
                Flush();
                k = hk; n = 0; lastWord = -1; counting.Clear();
            }
            int p = at[0] = places[k][0] + off;
            n++;
            if (Counts(c, pt, at, ref p, out _, ref lastWord, out bool ww)) counting.Add(off * 2 + (ww ? 1 : 0));
        }
        Flush();
        if (words > 1) found.Sort();
        int whole = 0, verses = 0;
        for (int i = 0, v = 0, last = -1; i < found.Count; i++)
        {
            whole += found[i] & 1;
            v = VerseFrom(c.Starts, v, found[i] >> 1);
            if (v != last) { verses++; last = v; }
        }
        return ([.. found], raw, whole, verses);

        void Flush()
        {
            if (k < 0) return;
            raw += n * places[k].Length;
            if (counting.Count == 0) return;
            words++;
            foreach (int s in places[k])
                foreach (int o in counting) found.Add(s * 2 + o);
        }
    }

    // A word form (Scores.FormScores) of term t, as a whole word anywhere. Its hits count for the score, coverage and
    // nearness like the typed word's, but not in the word's Verses: the weight stays the typed word's.
    // related: a related word's hit, put aside for KeepRelated.
    static void ScanForm(Corpus c, string form, int score, int t, List<(int V, MatchInfo M)> into, bool related = false)
    {
        string f = Fold.Apply(form);
        foreach (int p in c.Words.GetValueOrDefault(f, []))
        {
            bool dia = SameIgnoringCase(c.Text.AsSpan(p, f.Length), form);
            int s = dia ? score : score * Scores.WholeFolded / Scores.WholeExact;
            int v = c.VerseIndexAt(p);
            var m = new MatchInfo(t, p - c.Starts[v], f.Length, true, dia, false, s, Kind: related ? MatchKind.Related : MatchKind.Form);
            into.Add((v, m));
        }
    }

    static bool NieTyped(List<Term> terms, int words) =>
        terms.Take(words).Any(x => !x.IsPhrase && !x.Exact && Fold.Apply(x.Text) == "nie");

    // Every "moet ... nie" with at most NearGap words between and no . ? ! ; : ("moet dan nie"), for Corpus.MoetNie.
    internal static (int V, int Start, int Length)[] AllMoetNie(Corpus c)
    {
        var found = new List<(int, int, int)>();
        int[] nies = c.Words["nie"];
        foreach (int p in c.Words["moet"])
        {
            int i = ~Array.BinarySearch(nies, p), from = p + "moet".Length;   // the next nie (none starts at p)
            if (i == nies.Length) break;
            int v = c.VerseIndexAt(p);
            if (c.VerseIndexAt(nies[i]) != v || c.Text.AsSpan(from, nies[i] - from).ContainsAny(".?!;:")
                || WordsBetween(c.Text, from, nies[i]) > Scores.NearGap) continue;
            found.Add((v, p - c.Starts[v], nies[i] + "nie".Length - p));
        }
        return [.. found];
    }

    // The kept terms' hits into their verses, in term order.
    static void RecordHits(List<(int V, MatchInfo M)> buf, Dictionary<int, Acc> acc, int termCount)
    {
        foreach (var (v, m) in buf)
        {
            if (!acc.TryGetValue(v, out var a)) acc[v] = a = new Acc(termCount);
            if (m.Kind == MatchKind.Related) { (a.Related ??= []).Add(m); continue; }
            a.Add(m);
        }
    }

    // A related word's hit counts only next to a whole-word match (exact or form) of another query word: at most
    // NearGap words between, no . ? ! ; between. The rest are dropped, and a verse left with
    // no match at all with them.
    static void KeepRelated(Corpus c, Dictionary<int, Acc> acc, int words)
    {
        foreach (var (v, a) in acc.ToList())
        {
            if (a.Related is null) continue;
            string text = c.VerseText(v);
            bool kept = false;
            int own = a.Matches.Count;   // only these count as neighbours, not another kept related hit
            foreach (var r in a.Related)
            {
                for (int i = 0; i < own; i++)
                {
                    var m = a.Matches[i];
                    if (!m.WholeWord || m.Term >= words || m.Term == r.Term) continue;
                    var (from, to) = m.Start < r.Start ? (m.Start + m.Length, r.Start) : (r.Start + r.Length, m.Start);
                    if (from > to || WordsBetween(text, from, to) > Scores.NearGap
                        || text.AsSpan(from, to - from).ContainsAny(".?!;")) continue;
                    a.Add(r);
                    kept = true;
                    break;
                }
            }
            a.Related = null;
            if (a.Matches.Count == 0) acc.Remove(v);
            else if (kept)
            {
                // TermScores reads each term's matches as one block.
                var sorted = a.Matches.OrderBy(x => x.Term).ToList();
                a.Matches.Clear();
                a.Matches.AddRange(sorted);
            }
        }
    }

    static int WordsBetween(string text, int from, int to)
    {
        int n = 0;
        bool inWord = false;
        for (int i = from; i < to; i++)
        {
            bool w = char.IsLetterOrDigit(text[i]);
            if (w && !inWord) n++;
            inWord = w;
        }
        return n;
    }

    // A phrase's words: letters and digits, split at spaces and punctuation ("hef ’n klaaglied": hef, n, klaaglied).
    static string[] Words(string s) =>
        s.Split([.. s.Where(ch => !char.IsLetterOrDigit(ch)).Distinct()], StringSplitOptions.RemoveEmptyEntries);

    // Words 1.. follow the word at p in order, each after spaces or punctuation only, within the verse
    // ("herder niks" finds "herder; niks"). Fills `at` with where each word starts.
    // cross (the phrase bonus, for pairs): the words may also run over a verse break.
    static bool Follow(string folded, int p, string[] words, int[] at, bool cross = false)
    {
        at[0] = p;
        int i = p + words[0].Length;
        for (int k = 1; k < words.Length; k++)
        {
            int j = i;
            while (j < folded.Length && (cross || folded[j] != '\n') && !char.IsLetterOrDigit(folded[j])) j++;
            if (j == i || string.CompareOrdinal(folded, j, words[k], 0, words[k].Length) != 0) return false;
            at[k] = j;
            i = j + words[k].Length;
        }
        return true;
    }

    // A word with stars: ge*nes has the pieces ge and nes; OpenStart / OpenEnd: a star at that end.
    sealed record StarWord(string[] Pieces, bool OpenStart, bool OpenEnd);

    // The words of a text with stars. A lone * is any one word. First or last (lead, trail: how many) it is taken off
    // the words and added by Widen once the rest has matched (it must be there and is marked).
    static List<StarWord> Starred(string text, out int lead, out int trail)
    {
        var words = text.Split([.. text.Where(ch => ch != '*' && !char.IsLetterOrDigit(ch)).Distinct()], StringSplitOptions.RemoveEmptyEntries)
            .Select(w => new StarWord(w.Split('*', StringSplitOptions.RemoveEmptyEntries), w[0] == '*', w[^1] == '*')).ToList();
        lead = trail = 0;
        while (words.Count > 0 && words[0].Pieces.Length == 0) { words.RemoveAt(0); lead++; }
        while (words.Count > 0 && words[^1].Pieces.Length == 0) { words.RemoveAt(words.Count - 1); trail++; }
        return words;
    }

    // A hit (p, len) widened by lead words before it and trail words after it, as a lone * between words is filled
    // (over punctuation, not over a verse break unless cross); false when the words aren't there.
    static bool Widen(string text, ref int p, ref int len, int lead, int trail, bool cross)
    {
        int start = p, end = p + len;
        for (int n = 0; n < trail; n++)
        {
            int s = end;
            while (s < text.Length && (cross || text[s] != '\n') && IsBoundary(text, s)) s++;
            if (IsBoundary(text, s)) return false;
            for (end = s; !IsBoundary(text, end); end++) { }
        }
        for (int n = 0; n < lead; n++)
        {
            int s = start;
            while (s > 0 && (cross || text[s - 1] != '\n') && IsBoundary(text, s - 1)) s--;
            if (IsBoundary(text, s - 1)) return false;
            for (start = s; !IsBoundary(text, start - 1); start--) { }
        }
        p = start; len = end - start;
        return true;
    }

    // Like Follow, for words with stars: the first one's first piece stands at p, and each word fills its word in the
    // text. text: folded, or as it is for ==; pieces: all the words' pieces, folded alike; at: where each starts.
    static bool FollowStarred(string text, int p, List<StarWord> words, string[] pieces, int[] at, bool cross)
    {
        int start = p, k = 0;
        for (int w = 0; w < words.Count; w++)
        {
            int end = start;
            while (!IsBoundary(text, end)) end++;
            int i = start;
            for (int n = 0; n < words[w].Pieces.Length; n++, k++)
            {
                bool atStart = n == 0 && (w == 0 || !words[w].OpenStart);
                if (!atStart && n == words[w].Pieces.Length - 1 && !words[w].OpenEnd) i = Math.Max(i, end - pieces[k].Length);
                int j = atStart ? i : text.IndexOf(pieces[k], i, end - i, StringComparison.Ordinal);
                if (j < 0 || j + pieces[k].Length > end || string.CompareOrdinal(text, j, pieces[k], 0, pieces[k].Length) != 0) return false;
                at[k] = j;
                i = j + pieces[k].Length;
            }
            if (!words[w].OpenEnd && i != end) return false;
            if (w == words.Count - 1) return true;
            start = end;
            while (start < text.Length && (cross || text[start] != '\n') && IsBoundary(text, start)) start++;
            if (start == end || IsBoundary(text, start)) return false;
        }
        return true;
    }

    // 1 when every typed word only the first verse has comes before every one only the second has;
    // down to PairOrderFloor when all such cross pairs are inverted (copies of a typed word count once).
    static double PairOrderFactor(Acc a, Acc b, int words, int[] first)
    {
        int cross = 0, inv = 0;
        for (int i = 0; i < words; i++)
        {
            if (first[i] != i || a.Best[i] == 0 || b.Best[i] > 0) continue;
            for (int j = 0; j < words; j++)
            {
                if (first[j] != j || b.Best[j] == 0 || a.Best[j] > 0) continue;
                cross++; if (i > j) inv++;
            }
        }
        return cross == 0 ? 1 : 1 - (1 - Scores.PairOrderFloor) * inv / cross;
    }

    static bool Adds(Acc x, Acc y, int words)
    {
        for (int t = 0; t < words; t++) if (x.Best[t] > 0 && y.Best[t] == 0) return true;
        return false;
    }

    static bool SameChapter(Corpus c, int v) => v + 1 < c.Verses.Length
        && c.Verses[v].BookId == c.Verses[v + 1].BookId && c.Verses[v].AovCh == c.Verses[v + 1].AovCh;

    static string PairText(Corpus c, int v) => c.VerseText(v) + "\n" + c.VerseText(v + 1);


    static bool IsBoundary(string s, int i) => i < 0 || i >= s.Length || !char.IsLetterOrDigit(s[i]);

    // The whole word (folded) around position p.
    // The whole-word-only entry for a folded word (one letter: whole words only, no exceptions); null: none.
    static HashSet<string>? OnlyFor(string folded) =>
        folded.Length == 1 ? [] : WholeWord.Only.GetValueOrDefault(folded);

    // Whether the word around p is on the list, cached per distinct word.
    static bool Allowed(Corpus c, int p, HashSet<string> only, Dictionary<string, bool> cache)
    {
        if (only.Count == 0) return false;
        var word = WordAt(c, p);
        var lookup = cache.GetAlternateLookup<ReadOnlySpan<char>>();
        if (!lookup.TryGetValue(word, out bool ok))
        {
            string name = word.ToString();
            cache[name] = ok = WholeWord.Listed(only, name);
        }
        return ok;
    }

    static ReadOnlySpan<char> WordAt(Corpus c, int p)
    {
        int s = p, e = p;
        while (!IsBoundary(c.Text, s - 1)) s--;
        while (!IsBoundary(c.Text, e)) e++;
        return c.Folded.AsSpan(s, e - s);
    }

    // Case is compared only for the words in Scores.CaseWords ("Die HERE sê": only HERE counts).
    // At a sentence start a capital says nothing (nor do the AOV's all-caps pericope starts, "HY", "EK",
    // which always stand there), so such a word gets no case bonus, whatever case was typed.
    // HERE is the exception: there the capitals still mean the divine name.
    static bool ListedWordsCaseExact(string text, int[] at, string[] words)
    {
        for (int k = 0; k < words.Length; k++)
            if (Scores.CaseWords.Contains(words[k]) &&
                (!text.AsSpan(at[k], words[k].Length).SequenceEqual(words[k]) ||
                 !words[k].Equals("HERE", StringComparison.OrdinalIgnoreCase) && SentenceStart(text, at[k])))
                return false;
        return true;
    }

    // A sentence starts after . ! ? or : (the AOV starts speech after a colon with a capital), also across
    // verses: a verse that continues the previous one's sentence ("…, Hy") is not a start. The word after
    // a sentence-initial ’n counts too, since ’n is never capitalised ("’n Koning", "’N NAAM").
    static bool SentenceStart(string text, int i)
    {
        int j = i - 1;
        while (j >= 0 && (char.IsWhiteSpace(text[j]) || text[j] is '(' or ')' or '"' or '„' or '“' or '”')) j--;
        if (j < 0 || text[j] is '.' or '!' or '?' or ':') return true;
        return j >= 1 && text[j] is 'n' or 'N' && text[j - 1] is '’' or '\'' && IsBoundary(text, j - 2)
            && SentenceStart(text, j - 1);
    }

    // Equal apart from case (and ’ vs '): i.e. the diacritics are as typed.
    static bool SameIgnoringCase(ReadOnlySpan<char> a, string b)
    {
        for (int i = 0; i < a.Length; i++)
            if (Norm(a[i]) != Norm(b[i])) return false;
        return true;
        static char Norm(char c) => c is '’' or '‘' ? '\'' : char.ToLowerInvariant(c);
    }

    // Each typed word once (a word typed twice, or folding alike, shares one), by weight, ties
    // in typed order; the first Scores.Shades not under Scores.GreyUnder get a shade 0, 1, ...; the rest null
    // (grey). Bonus terms none. By term.
    public static int?[] Shades(List<TermInfo> infos)
    {
        var byTerm = new int?[infos.Count];
        var words = infos.Select((t, i) => (t, i)).Where(x => !x.t.IsPhraseBonus && !x.t.IsNearBonus)
            .GroupBy(x => x.t.Folded).OrderByDescending(g => g.First().t.Weight).ThenBy(g => g.First().i).ToList();
        int next = 0;
        foreach (var g in words)
        {
            var t = g.First().t;
            int? shade = t.Weight < Scores.GreyUnder || next >= Scores.Shades ? null : next++;
            foreach (var x in g) byTerm[x.i] = shade;
        }
        return byTerm;
    }

    // The typed words' and phrases' matches (not the phrase bonus, whose words are matched on
    // their own), in order, overlapping ones merged, so they can be marked without checking overlaps.
    // A merged span carries the kind (whole word, diacritics, case) and shade of its best-scoring match.
    public static List<Span> Spans(List<MatchInfo> matches, List<TermInfo> terms, int?[] shades)
    {
        var spans = new List<Span>();
        int best = 0;
        foreach (var m in matches.Where(m => !terms[m.Term].IsPhraseBonus).OrderBy(m => m.Start))
        {
            if (spans.Count > 0 && spans[^1] is var last && m.Start < last.Start + last.Length)
            {
                int end = Math.Max(last.Start + last.Length, m.Start + m.Length);
                spans[^1] = m.Score > best
                    ? new Span(last.Start, end - last.Start, m.WholeWord, m.DiacriticsExact, m.CaseExact, shades[m.Term], m.Kind)
                    : last with { Length = end - last.Start };
                best = Math.Max(best, m.Score);
            }
            else
            {
                spans.Add(new Span(m.Start, m.Length, m.WholeWord, m.DiacriticsExact, m.CaseExact, shades[m.Term], m.Kind));
                best = m.Score;
            }
        }
        return spans;
    }
}
