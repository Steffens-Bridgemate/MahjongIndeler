namespace Tsump.Services;

// The weekly table-assignment algorithm, free of app dependencies on purpose: this file is also
// compiled into the Simulation bench (linked in Simulation.csproj), so a replayed season is
// produced by exactly the code the organizer app runs — there is no second copy to drift.

/// <summary>A table as the algorithm sees it: the seating record plus how many of them played.</summary>
public sealed record AssignmentTable(IReadOnlyList<Guid> PlayerIds, int PlayerCount);

public sealed record AssignmentHanchan(
    Guid Id, DateTime Date, TimeSpan? StartTime,
    IReadOnlyList<Guid> PresentMemberIds, IReadOnlyList<AssignmentTable> Tables,
    bool IsFinalized, bool ExcludeFromOptimization);

/// <summary>What a member brings into the current round from before it (see
/// <see cref="TableAssignmentCore.ComputeCarryOver"/>).</summary>
public sealed record AssignmentMember(
    double ExtraThreePlayerTableCount, int HanchansBeforeRound, bool LastHanchanWasThreePlayer);

public sealed record AssignmentOptions
{
    /// <summary>Complete greedy + local-search runs; the cheapest seating wins.</summary>
    public int Restarts { get; init; } = 10;

    /// <summary>How far (in 3-player tables) a candidate's balance may sit from the cutoff and still
    /// be interchangeable with the others around it. Inside that band the choice of who takes a
    /// 3-player seat is made on meeting spread instead. Tuned on the 2026-2 and 2026-3 seasons.
    /// Kept narrow on purpose: the band has no memory, so at 0.2 the same player could be passed
    /// over on meeting spread several evenings running — a regular who was fourth in line for six
    /// seats ended a whole round without a 3-player table. At 0.1 that did not happen in any
    /// replay, and nearly all of the gain in meeting spread remains (it is lost without a band).</summary>
    public double DutyTolerance { get; init; } = 0.1;

    /// <summary>A member's first hanchans, during which they are kept off 3-player tables.</summary>
    public int NewcomerHanchans { get; init; } = 2;

    public double SameDayRepeatPenalty { get; init; } = 10.0;

    /// <summary>When drawing the first hanchan of a date, also consider the hanchan that will
    /// follow it with the same players. Without this, two players who share a table of four in the
    /// first hanchan can both come due for a 3-player seat in the second and land at the same
    /// table of three — an avoidable repeat on about one two-hanchan evening in ten. Harmless
    /// when no second hanchan follows: it only chooses between first-hanchan seatings.</summary>
    public bool LookAheadToSecondHanchan { get; init; } = true;

    /// <summary>When a later hanchan of a date still ends up with two players meeting again that
    /// evening, retry with a wider tolerance, so that someone slightly less due takes the 3-player
    /// seat instead. The club treats meeting twice in one evening as worse than a turn taken a
    /// little early (which the balance pays back anyway). Needed where the look-ahead cannot
    /// help: the rare evening on which no first-hanchan seating works out, and whenever someone
    /// arrives late or leaves early.</summary>
    public bool WidenToleranceAgainstSameDayRepeats { get; init; } = true;
}

/// <summary>One player's 3-player-table account over a set of hanchans.</summary>
/// <param name="Expected">The 3-player tables the player would have had at the club's average
/// rate: (all 3-player seats ÷ all seats) × the hanchans they were seated in. Every hanchan
/// counts the same, whether it needed 3-player tables or not, so "balance 0 for everyone" means
/// "the same percentage for everyone" — the yardstick members read off the History page.</param>
public sealed record DutyStanding(int Attended, int ThreeTables, double Expected);

/// <summary>What one member carries into a new round.</summary>
public sealed record RoundCarryOver(
    double Value, int HanchansBeforeRound, bool LastHanchanWasThreePlayer,
    int Attended, int ThreeTables, double Expected, double CarriedIn);

public static class TableAssignmentCore
{
    // Carried balances are rounded to the member form's step and capped at half a table. With a
    // cap of a whole table, a regular who came in well ahead could go a full round without any
    // 3-player table — in a replay of 2026-2 into 2026-3 that happened to one of the 26 regulars
    // in about every second round, against one round in eight at half a table. Fairness over the
    // two rounds together came out the same, so the larger cap bought nothing but raised eyebrows.
    public const int CarryOverDecimals = 1;
    public const double CarryOverLimit = 0.5;

    // Weight of "prefer the lower balance" inside the tolerance band. Small enough that any real
    // difference in meeting cost wins (the smallest is about 1/attendance), so it only decides
    // between seatings that are otherwise equally good — e.g. early in a round, when nobody has
    // met anybody yet and the band would otherwise be a lottery.
    private const double BalanceTieBreak = 0.01;

    // Added to the tolerance, one after the other, while a later hanchan of a date still has a
    // same-evening repeat. Stepwise, so the turn order is bent no further than needed.
    private static readonly double[] WiderTolerances = { 0.2, 0.5, 1.0 };

    public static (int fourPlayerTables, int threePlayerTables) Layout(int playerCount)
    {
        var remainder = playerCount % 4;
        return remainder switch
        {
            0 => (playerCount / 4, 0),
            1 when playerCount >= 9 => ((playerCount - 9) / 4, 3),
            1 when playerCount == 5 => (1, 0),
            2 when playerCount >= 6 => ((playerCount - 6) / 4, 2),
            3 => ((playerCount - 3) / 4, 1),
            _ => (0, 0),
        };
    }

    /// <summary>Attendance, 3-player tables and the expected number of them per player over the
    /// given hanchans. The single definition behind the assignment, the History page and the round
    /// carry-over.</summary>
    public static Dictionary<Guid, DutyStanding> Standings(IEnumerable<AssignmentHanchan> hanchans)
    {
        var attended = new Dictionary<Guid, int>();
        var seated = new Dictionary<Guid, int>();
        var threes = new Dictionary<Guid, int>();
        var seats = 0;
        var threeSeats = 0;

        foreach (var hanchan in hanchans)
        {
            foreach (var id in hanchan.PresentMemberIds)
                attended[id] = attended.GetValueOrDefault(id) + 1;

            foreach (var table in hanchan.Tables)
                foreach (var id in table.PlayerIds)
                {
                    seated[id] = seated.GetValueOrDefault(id) + 1;
                    seats++;
                    if (table.PlayerCount == 3)
                    {
                        threes[id] = threes.GetValueOrDefault(id) + 1;
                        threeSeats++;
                    }
                }
        }

        // Per seat, not per attendance: someone marked present in a hanchan that has no tables
        // (yet) owes nothing for it, and the expected values then add up to exactly the 3-player
        // seats that were played.
        var clubRate = seats == 0 ? 0 : (double)threeSeats / seats;
        return attended.Keys.Union(seated.Keys).ToDictionary(
            id => id,
            id => new DutyStanding(
                attended.GetValueOrDefault(id), threes.GetValueOrDefault(id),
                clubRate * seated.GetValueOrDefault(id)));
    }

    /// <summary>What each member takes into a new round: the 3-player balance the algorithm ranks
    /// on (tables played plus what was carried in, minus the expected number), so a surplus or shortfall is
    /// paid back instead of forgotten; how many hanchans they have played, so regulars are not
    /// treated as newcomers again; and whether their last hanchan was at a 3-player table, so
    /// "never twice in a row" also holds across the reset.</summary>
    public static Dictionary<Guid, RoundCarryOver> ComputeCarryOver(
        IReadOnlyDictionary<Guid, AssignmentMember> members, IReadOnlyList<AssignmentHanchan> hanchans)
    {
        var counted = hanchans.Where(h => !h.ExcludeFromOptimization).ToList();
        var standings = Standings(counted);
        var lastCounted = counted
            .Where(h => h.IsFinalized)
            .OrderByDescending(h => h.Date.Date)
            .ThenByDescending(h => h.StartTime ?? TimeSpan.Zero)
            .ToList();

        var result = new Dictionary<Guid, RoundCarryOver>();
        foreach (var (id, member) in members)
        {
            var standing = standings.GetValueOrDefault(id) ?? new DutyStanding(0, 0, 0);
            var balance = standing.ThreeTables + member.ExtraThreePlayerTableCount - standing.Expected;
            var value = Math.Clamp(
                Math.Round(balance, CarryOverDecimals, MidpointRounding.AwayFromZero),
                -CarryOverLimit, CarryOverLimit);
            if (value == 0)
                value = 0; // normalises -0.0, which would otherwise be stored and shown as "-0"

            var last = lastCounted.FirstOrDefault(h => h.PresentMemberIds.Contains(id));
            var lastWasThree = last != null ? HadThreePlayerTable(last, id) : member.LastHanchanWasThreePlayer;

            result[id] = new RoundCarryOver(
                value,
                member.HanchansBeforeRound + hanchans.Count(h => h.PresentMemberIds.Contains(id)),
                lastWasThree,
                standing.Attended, standing.ThreeTables, standing.Expected,
                member.ExtraThreePlayerTableCount);
        }
        return result;
    }

    /// <summary>
    /// Seats the present players at tables of 4 (preferred) and 3. Returns the tables as player
    /// lists, 3-player tables first.
    /// 1. Who takes a 3-player seat: lowest balance first (3-player tables played minus what the
    ///    club's average rate would have given), which steers everyone towards the same
    ///    percentage. Not eligible unless there is no other way: whoever sat at one in the hanchan
    ///    before, and newcomers in their first hanchans.
    /// 2. Who sits with whom: minimal meeting cost, searched jointly with the choice among
    ///    candidates whose balance is within the tolerance of the cutoff.
    /// 3. First hanchan of a date: among the seatings found, prefer one after which the second
    ///    hanchan can be drawn without same-evening repeats.
    /// </summary>
    public static List<List<Guid>> Assign(
        IReadOnlyList<Guid> presentPlayerIds,
        IReadOnlyList<AssignmentHanchan> allHistory,
        IReadOnlyDictionary<Guid, AssignmentMember> members,
        Guid? currentSessionId, DateTime? currentDate, bool currentDateExcluded,
        Random rng, AssignmentOptions? options = null)
    {
        options ??= new AssignmentOptions();
        var n = presentPlayerIds.Count;
        if (n < 3)
            return new List<List<Guid>>();

        var (_, threePlayerTables) = Layout(n);
        var slots = threePlayerTables * 3;
        var currentDay = currentDate?.Date;

        // History filter:
        //  - Drop the current session (avoid self-contamination during regeneration).
        //  - Same-date hanchans always count (one event running across several hanchans).
        //  - Other-date hanchans count only if BOTH sides are non-excluded.
        var others = allHistory.Where(s => s.Id != currentSessionId).ToList();
        var history = others
            .Where(s => (currentDay.HasValue && s.Date.Date == currentDay.Value)
                        || (!currentDateExcluded && !s.ExcludeFromOptimization))
            .ToList();

        var index = new Dictionary<Guid, int>(n);
        for (int i = 0; i < n; i++)
            index[presentPlayerIds[i]] = i;

        var standings = Standings(history);
        var attendance = new int[n];
        var balance = new double[n];
        var newcomer = new bool[n];
        for (int i = 0; i < n; i++)
        {
            var id = presentPlayerIds[i];
            var member = members.GetValueOrDefault(id);
            var standing = standings.GetValueOrDefault(id);
            attendance[i] = standing?.Attended ?? 0;
            // A free-play evening stands outside the competition: it adds nothing to the balance, so
            // it must not collect on it either. With the history filtered out, the carried value
            // would otherwise be all that is left to rank on, and the same few players would be
            // first in line on every free-play evening until the next round.
            var carried = currentDateExcluded ? 0 : member?.ExtraThreePlayerTableCount ?? 0;
            // Tonight's own hanchan adds the same to everyone present, so it drops out of the ranking.
            balance[i] = (standing?.ThreeTables ?? 0) + carried - (standing?.Expected ?? 0);
            // Counted over every hanchan, free-play evenings included: the exemption is about
            // being new to the club, not about what the optimizer happens to look at.
            var played = (member?.HanchansBeforeRound ?? 0)
                         + others.Count(s => s.PresentMemberIds.Contains(id));
            newcomer[i] = played < options.NewcomerHanchans;
        }

        var cost = BuildCostMatrix(history, index, attendance, currentDay, options.SameDayRepeatPenalty, out var sameDay);

        // 21 players, second hanchan of a date: rearranges the first hanchan so that no pair
        // repeats and nobody plays a 3-player table twice that day — a guarantee the general
        // search can only approximate.
        var special = TryBuildSpecialCase21SecondHanchan(
            presentPlayerIds, index, others, currentDay, cost, balance, newcomer, options.DutyTolerance);
        if (special != null)
            return ToGuids(special, presentPlayerIds);

        var blocked = FindBlockedPlayers(
            history, presentPlayerIds, members, currentSessionId, currentDay, currentDateExcluded, allHistory);

        // Candidate order for the 3-player seats. Regulars who are free to go come first; then
        // regulars who would sit at one twice in a row; newcomers only when nothing else is left.
        int Tier(int i) => (newcomer[i] ? 2 : 0) + (blocked[i] ? 1 : 0);
        var tieBreak = new double[n];
        for (int i = 0; i < n; i++)
            tieBreak[i] = rng.NextDouble();
        var order = Enumerable.Range(0, n)
            .OrderBy(Tier).ThenBy(i => balance[i]).ThenBy(i => tieBreak[i])
            .ToList();

        // Every seating found for one tolerance, cheapest first.
        List<(double Score, List<int[]> Tables)> Search(double tolerance)
        {
            // The tolerance band: candidates whose balance is close enough to the cutoff that it would
            // be arbitrary to tell them apart; which of them go is decided on meeting spread. Everyone
            // clearly ahead of the cutoff always goes. The band is taken within the group the cutoff
            // falls in — normally the free regulars, but it can be the blocked or the newcomers when
            // there are too few free regulars, or everybody on the first evening of a fresh start.
            // Without a band there, equal balances would be split by lot, and a draw by lot can put
            // two players at a table of three who already met in the evening's first hanchan.
            var must = new List<int>();
            var band = new List<int>();
            bool[]? inBand = null;
            if (slots > 0 && slots < n)
            {
                var cutoffTier = Tier(order[slots - 1]);
                var cutoff = balance[order[slots - 1]];
                if (Tier(order[slots]) == cutoffTier)
                {
                    inBand = new bool[n];
                    foreach (var i in order)
                    {
                        if (Tier(i) < cutoffTier)
                            must.Add(i);
                        else if (Tier(i) == cutoffTier)
                        {
                            if (Math.Abs(balance[i] - cutoff) <= tolerance + 1e-9)
                            {
                                band.Add(i);
                                inBand[i] = true;
                            }
                            else if (balance[i] < cutoff)
                                must.Add(i);
                        }
                    }
                }
            }

            var candidates = new List<(double Score, List<int[]> Tables)>();
            for (int restart = 0; restart < Math.Max(1, options.Restarts); restart++)
            {
                List<int> threePool;
                if (inBand != null)
                {
                    // A different starting pick from the band each time, so the restarts explore
                    // different pools and not only different seatings of the same one.
                    var shuffled = new List<int>(band);
                    Shuffle(shuffled, rng);
                    threePool = must.Concat(shuffled.Take(slots - must.Count)).ToList();
                }
                else
                    threePool = order.Take(slots).ToList();

                var inPool = new bool[n];
                foreach (var i in threePool)
                    inPool[i] = true;
                var fourPool = Enumerable.Range(0, n).Where(i => !inPool[i]).ToList();

                var tables = FormTablesGreedy(threePool, 3, cost, rng);
                tables.AddRange(FormTablesGreedy(fourPool, 4, cost, rng));
                ImproveBySwaps(tables, cost, inBand, balance);

                candidates.Add((Score(tables, cost, balance), tables));
            }

            candidates.Sort((a, b) => a.Score.CompareTo(b.Score));
            return candidates;
        }

        var candidates = Search(options.DutyTolerance);
        var best = candidates[0].Tables;

        // Only layouts with 3-player tables need the look-ahead: every avoidable same-evening
        // repeat seen in replays was a pair from one table of four meeting again at a table of
        // three. And only for the first hanchan of the date — once another one exists, the
        // same-day penalty in the cost matrix already does the job.
        if (options.LookAheadToSecondHanchan && slots > 0 && currentDay.HasValue
            && !others.Any(s => s.Date.Date == currentDay.Value && s.Tables.Count > 0))
        {
            var bestTotal = double.MaxValue;
            foreach (var (score, tables) in candidates)
            {
                // Sorted by score and the look-ahead can only add to it, so once a candidate's
                // own score reaches the best total nothing further can win. In the usual case
                // that is right after the first candidate turns out to need no repeats.
                if (score >= bestTotal)
                    break;

                var repeats = RepeatsInSecondHanchan(
                    tables, presentPlayerIds, index, others, members, currentDay.Value, currentDateExcluded, rng, options);
                var total = score + options.SameDayRepeatPenalty * repeats;
                if (total < bestTotal)
                {
                    bestTotal = total;
                    best = tables;
                }
            }
        }
        else if (options.WidenToleranceAgainstSameDayRepeats && slots > 0)
        {
            var repeats = SameDayRepeats(best, sameDay);
            foreach (var extra in WiderTolerances)
            {
                if (repeats == 0)
                    break;
                var wider = Search(options.DutyTolerance + extra)[0].Tables;
                var widerRepeats = SameDayRepeats(wider, sameDay);
                if (widerRepeats < repeats)
                {
                    best = wider;
                    repeats = widerRepeats;
                }
            }
        }

        return ToGuids(best, presentPlayerIds);
    }

    /// <summary>Draws the hanchan that would follow <paramref name="firstHanchan"/> with the same
    /// players — by this same algorithm, so every rule applies as it really will — and counts the
    /// pairs that would share a table in both. Late arrivals and early leavers make the real
    /// second hanchan differ; the look-ahead is then a good guess instead of a guarantee.</summary>
    private static int RepeatsInSecondHanchan(
        List<int[]> firstHanchan, IReadOnlyList<Guid> presentPlayerIds, Dictionary<Guid, int> index,
        List<AssignmentHanchan> others, IReadOnlyDictionary<Guid, AssignmentMember> members,
        DateTime currentDay, bool currentDateExcluded, Random rng, AssignmentOptions options)
    {
        var n = presentPlayerIds.Count;
        var together = new bool[n, n];
        foreach (var table in firstHanchan)
            for (int a = 0; a < table.Length; a++)
                for (int b = a + 1; b < table.Length; b++)
                    together[table[a], table[b]] = together[table[b], table[a]] = true;

        // Finalized, because that is what a stored hanchan is by the time the next one is drawn
        // and the "never twice in a row" rule only looks at finalized ones.
        var first = new AssignmentHanchan(
            Guid.NewGuid(), currentDay, null, presentPlayerIds,
            firstHanchan.Select(t => new AssignmentTable(t.Select(i => presentPlayerIds[i]).ToList(), t.Length)).ToList(),
            IsFinalized: true, currentDateExcluded);

        var second = Assign(
            presentPlayerIds, others.Append(first).ToList(), members,
            null, currentDay, currentDateExcluded, rng,
            // Without the widening: the point is to find a first hanchan after which the second
            // needs no bending of the turn order at all.
            options with { LookAheadToSecondHanchan = false, WidenToleranceAgainstSameDayRepeats = false });

        var repeats = 0;
        foreach (var table in second)
            for (int a = 0; a < table.Count; a++)
                for (int b = a + 1; b < table.Count; b++)
                    if (together[index[table[a]], index[table[b]]])
                        repeats++;
        return repeats;
    }

    private static List<List<Guid>> ToGuids(List<int[]> tables, IReadOnlyList<Guid> ids) =>
        tables.Select(t => t.Select(i => ids[i]).ToList()).ToList();

    private static int SameDayRepeats(List<int[]> tables, bool[,] sameDay)
    {
        var repeats = 0;
        foreach (var table in tables)
            for (int a = 0; a < table.Length; a++)
                for (int b = a + 1; b < table.Length; b++)
                    if (sameDay[table[a], table[b]])
                        repeats++;
        return repeats;
    }

    private static bool HadThreePlayerTable(AssignmentHanchan hanchan, Guid id) =>
        hanchan.Tables.Any(t => t.PlayerCount == 3 && t.PlayerIds.Contains(id));

    /// <summary>
    /// The cost of seating each pair together: met² / min(attendance). The min is the most often
    /// the pair could have met, so occasional visitors aren't penalised for one meeting; the
    /// square makes every further repeat dearer, which stops repeats piling up on the most loyal
    /// attenders. A pair that already met the SAME day carries a flat penalty on top, so a second
    /// hanchan of an evening avoids repeat opponents wherever the head count allows.
    /// An array, not a keyed lookup: the search reads it millions of times.
    /// </summary>
    private static double[,] BuildCostMatrix(
        List<AssignmentHanchan> history, Dictionary<Guid, int> index, int[] attendance,
        DateTime? currentDay, double sameDayPenalty, out bool[,] sameDay)
    {
        var n = attendance.Length;
        var met = new int[n, n];
        sameDay = new bool[n, n];
        var seated = new List<int>(4);

        foreach (var hanchan in history)
        {
            var today = currentDay.HasValue && hanchan.Date.Date == currentDay.Value;
            foreach (var table in hanchan.Tables)
            {
                seated.Clear();
                foreach (var id in table.PlayerIds)
                    if (index.TryGetValue(id, out var i))
                        seated.Add(i);

                for (int a = 0; a < seated.Count; a++)
                    for (int b = a + 1; b < seated.Count; b++)
                    {
                        met[seated[a], seated[b]]++;
                        met[seated[b], seated[a]]++;
                        if (today)
                            sameDay[seated[a], seated[b]] = sameDay[seated[b], seated[a]] = true;
                    }
            }
        }

        var cost = new double[n, n];
        for (int a = 0; a < n; a++)
            for (int b = 0; b < n; b++)
            {
                if (a == b) continue;
                var possible = Math.Min(attendance[a], attendance[b]);
                var value = possible > 0 ? (double)(met[a, b] * met[a, b]) / possible : 0;
                if (sameDay[a, b])
                    value += sameDayPenalty;
                cost[a, b] = value;
            }
        return cost;
    }

    /// <summary>
    /// Players who may not take a 3-player seat unless there is no other way: those who sat at
    /// one in the hanchan they attended just before this one, or in a later hanchan of the same
    /// date (so regenerating the first hanchan of an evening can't hand someone two). For a
    /// player with no earlier hanchan this round, the flag carried over the round reset decides.
    /// Hanchans on later dates are ignored — they are not "before" anything.
    /// </summary>
    private static bool[] FindBlockedPlayers(
        List<AssignmentHanchan> history, IReadOnlyList<Guid> presentPlayerIds,
        IReadOnlyDictionary<Guid, AssignmentMember> members,
        Guid? currentSessionId, DateTime? currentDay, bool currentDateExcluded,
        IReadOnlyList<AssignmentHanchan> allHistory)
    {
        // A hanchan not stored yet has no start time; it is then the newest of its date.
        var currentStart = allHistory.FirstOrDefault(s => s.Id == currentSessionId)?.StartTime;

        bool IsBefore(AssignmentHanchan s)
        {
            if (!currentDay.HasValue) return true;
            if (s.Date.Date != currentDay.Value) return s.Date.Date < currentDay.Value;
            return !currentStart.HasValue || (s.StartTime ?? TimeSpan.Zero) <= currentStart.Value;
        }

        var finalized = history.Where(s => s.IsFinalized).ToList();
        var before = finalized.Where(IsBefore)
            .OrderByDescending(s => s.Date.Date)
            .ThenByDescending(s => s.StartTime ?? TimeSpan.Zero)
            .ToList();
        var laterToday = finalized
            .Where(s => currentDay.HasValue && s.Date.Date == currentDay.Value && !IsBefore(s))
            .OrderBy(s => s.StartTime ?? TimeSpan.Zero)
            .ToList();

        var blocked = new bool[presentPlayerIds.Count];
        for (int i = 0; i < presentPlayerIds.Count; i++)
        {
            var id = presentPlayerIds[i];
            var previous = before.FirstOrDefault(s => s.PresentMemberIds.Contains(id));
            if (previous != null)
                blocked[i] = HadThreePlayerTable(previous, id);
            else if (!currentDateExcluded)
                blocked[i] = members.GetValueOrDefault(id)?.LastHanchanWasThreePlayer ?? false;

            var next = laterToday.FirstOrDefault(s => s.PresentMemberIds.Contains(id));
            if (next != null && HadThreePlayerTable(next, id))
                blocked[i] = true;
        }
        return blocked;
    }

    private static double TableCost(int[] table, double[,] cost)
    {
        double total = 0;
        for (int a = 0; a < table.Length; a++)
            for (int b = a + 1; b < table.Length; b++)
                total += cost[table[a], table[b]];
        return total;
    }

    /// <summary>Meeting cost of a whole seating, plus the mild preference for low balances at
    /// the 3-player tables that orders otherwise-equal seatings.</summary>
    private static double Score(List<int[]> tables, double[,] cost, double[] balance)
    {
        double total = 0;
        foreach (var table in tables)
        {
            total += TableCost(table, cost);
            if (table.Length == 3)
                foreach (var i in table)
                    total += BalanceTieBreak * balance[i];
        }
        return total;
    }

    /// <summary>Greedy seating: seed every table with a random player, then fill seat by seat
    /// with whoever fits the table best. Best of a number of random starts.</summary>
    private static List<int[]> FormTablesGreedy(List<int> players, int tableSize, double[,] cost, Random rng)
    {
        var numberOfTables = players.Count / tableSize;
        if (numberOfTables == 0)
            return new List<int[]>();

        List<List<int>>? best = null;
        var bestScore = double.MaxValue;
        var attempts = Math.Min(20, Math.Max(5, players.Count));

        for (int attempt = 0; attempt < attempts; attempt++)
        {
            var remaining = new List<int>(players);
            Shuffle(remaining, rng);

            var tables = new List<List<int>>(numberOfTables);
            for (int t = 0; t < numberOfTables; t++)
                tables.Add(new List<int>(tableSize) { remaining[t] });
            remaining.RemoveRange(0, numberOfTables);

            for (int seat = 1; seat < tableSize; seat++)
                foreach (var table in tables)
                {
                    if (remaining.Count == 0)
                        break;

                    var bestAt = 0;
                    var bestFit = double.MaxValue;
                    for (int p = 0; p < remaining.Count; p++)
                    {
                        double fit = 0;
                        foreach (var member in table)
                            fit += cost[member, remaining[p]];
                        if (fit < bestFit)
                        {
                            bestFit = fit;
                            bestAt = p;
                        }
                    }
                    table.Add(remaining[bestAt]);
                    remaining.RemoveAt(bestAt);
                }

            double score = 0;
            foreach (var table in tables)
                for (int a = 0; a < table.Count; a++)
                    for (int b = a + 1; b < table.Count; b++)
                        score += cost[table[a], table[b]];

            if (score < bestScore)
            {
                bestScore = score;
                best = tables;
            }
        }

        return best!.Select(t => t.ToArray()).ToList();
    }

    /// <summary>
    /// Hill-climb after the greedy seating: swap two players between tables while the score
    /// improves. Between tables of the same size any swap is allowed — it only changes who sits
    /// with whom. Between a 3-player and a 4-player table a swap changes who takes the 3-player
    /// seat, so it is allowed only when both players are in the tolerance band.
    /// </summary>
    private static void ImproveBySwaps(List<int[]> tables, double[,] cost, bool[]? inBand, double[] balance)
    {
        var improved = true;
        var guard = 0;
        while (improved && guard++ < 100)
        {
            improved = false;
            for (int t1 = 0; t1 < tables.Count; t1++)
                for (int t2 = t1 + 1; t2 < tables.Count; t2++)
                {
                    var a = tables[t1];
                    var b = tables[t2];
                    var crossSize = a.Length != b.Length;
                    if (crossSize && inBand == null)
                        continue;

                    for (int i = 0; i < a.Length; i++)
                        for (int j = 0; j < b.Length; j++)
                        {
                            if (crossSize && !(inBand![a[i]] && inBand[b[j]]))
                                continue;

                            var before = TableCost(a, cost) + TableCost(b, cost);
                            (a[i], b[j]) = (b[j], a[i]);
                            var after = TableCost(a, cost) + TableCost(b, cost);
                            if (crossSize)
                            {
                                // a[i] and b[j] are already swapped: whoever now sits at the
                                // 3-player table arrived, the other one left.
                                var (arrived, left) = a.Length == 3 ? (a[i], b[j]) : (b[j], a[i]);
                                after += BalanceTieBreak * (balance[arrived] - balance[left]);
                            }

                            if (after < before - 1e-12)
                                improved = true;
                            else
                                (a[i], b[j]) = (b[j], a[i]);
                        }
                }
        }
    }

    private static readonly int[][] Perms3 =
    {
        new[] {0,1,2}, new[] {0,2,1}, new[] {1,0,2},
        new[] {1,2,0}, new[] {2,0,1}, new[] {2,1,0},
    };

    /// <summary>
    /// 21 players, second hanchan of a date. The first hanchan must have had three 3-player and
    /// three 4-player tables with the same 21 players. Produces a rearrangement guaranteeing:
    ///   C1: nobody plays a 3-player table twice within the day;
    ///   C2: no pair shares a table twice within the day.
    /// Each new 3-player table takes one player from each earlier 4-player table; each new
    /// 4-player table takes one from each earlier 3-player table plus one "stayer" — the one
    /// player per earlier 4-player table who gets a 4-player table twice. The stayer is a newcomer
    /// if the table has one, otherwise whoever is highest on balance (within the tolerance), so
    /// the free pass goes to the player who least owes a 3-player table. Among the remaining
    /// arrangements the lowest meeting cost wins. Returns null if the conditions aren't met.
    /// </summary>
    private static List<int[]>? TryBuildSpecialCase21SecondHanchan(
        IReadOnlyList<Guid> presentPlayerIds, Dictionary<Guid, int> index,
        List<AssignmentHanchan> others, DateTime? currentDay,
        double[,] cost, double[] balance, bool[] newcomer, double tolerance)
    {
        if (presentPlayerIds.Count != 21 || !currentDay.HasValue)
            return null;

        var sameDate = others
            .Where(s => s.Date.Date == currentDay.Value && s.Tables.Count > 0)
            .ToList();
        if (sameDate.Count != 1) return null;

        var prior = sameDate[0];
        var priorThree = prior.Tables.Where(t => t.PlayerCount == 3).ToList();
        var priorFour = prior.Tables.Where(t => t.PlayerCount == 4).ToList();
        if (priorThree.Count != 3 || priorFour.Count != 3) return null;

        var priorPlayers = prior.Tables.SelectMany(t => t.PlayerIds).ToHashSet();
        if (priorPlayers.Count != 21 || !priorPlayers.SetEquals(presentPlayerIds))
            return null;

        // A[i][j]: player j of earlier 3-player table i. B[i][j]: player j of earlier 4-player table i.
        var A = priorThree.Select(t => t.PlayerIds.Select(g => index[g]).ToArray()).ToArray();
        var B = priorFour.Select(t => t.PlayerIds.Select(g => index[g]).ToArray()).ToArray();
        if (A.Any(t => t.Length != 3) || B.Any(t => t.Length != 4)) return null;

        var mayStay = new bool[3][];
        for (int i = 0; i < 3; i++)
        {
            var table = B[i];
            mayStay[i] = table.Any(p => newcomer[p])
                ? table.Select(p => newcomer[p]).ToArray()
                : table.Select(p => balance[p] >= table.Max(q => balance[q]) - tolerance - 1e-9).ToArray();
        }

        var bestTotal = double.MaxValue;
        var bestLeftover = new int[3];
        var bestSigma = new int[3][]; // bestSigma[i][k] = index in B[i] seated at new 3-player table k
        var bestPi = new int[3][];    // bestPi[i][k]    = index in A[i] seated at new 4-player table k
        var bestRho = new int[3];     // bestRho[k]      = earlier 4-player table whose stayer sits at new 4-player table k

        // For each choice of stayers (at most 4^3), the 3-player and 4-player sub-problems are
        // independent, which keeps the whole search at well under 100K cheap evaluations.
        for (int l0 = 0; l0 < 4; l0++)
        for (int l1 = 0; l1 < 4; l1++)
        for (int l2 = 0; l2 < 4; l2++)
        {
            if (!mayStay[0][l0] || !mayStay[1][l1] || !mayStay[2][l2])
                continue;

            int[] leftover = { l0, l1, l2 };
            var going = new int[3][];
            for (int i = 0; i < 3; i++)
                going[i] = Enumerable.Range(0, 4).Where(j => j != leftover[i]).ToArray();

            double best3 = double.MaxValue;
            int[][] localSigma = new int[3][];
            for (int s0 = 0; s0 < 6; s0++)
            for (int s1 = 0; s1 < 6; s1++)
            for (int s2 = 0; s2 < 6; s2++)
            {
                var σ0 = Perms3[s0]; var σ1 = Perms3[s1]; var σ2 = Perms3[s2];
                double s = 0;
                for (int k = 0; k < 3; k++)
                {
                    var b0 = B[0][going[0][σ0[k]]];
                    var b1 = B[1][going[1][σ1[k]]];
                    var b2 = B[2][going[2][σ2[k]]];
                    s += cost[b0, b1] + cost[b0, b2] + cost[b1, b2];
                }
                if (s < best3)
                {
                    best3 = s;
                    localSigma = new[]
                    {
                        new[] { going[0][σ0[0]], going[0][σ0[1]], going[0][σ0[2]] },
                        new[] { going[1][σ1[0]], going[1][σ1[1]], going[1][σ1[2]] },
                        new[] { going[2][σ2[0]], going[2][σ2[1]], going[2][σ2[2]] },
                    };
                }
            }

            double best4 = double.MaxValue;
            int[][] localPi = new int[3][];
            int[] localRho = new int[3];
            for (int p0 = 0; p0 < 6; p0++)
            for (int p1 = 0; p1 < 6; p1++)
            for (int p2 = 0; p2 < 6; p2++)
            for (int r = 0; r < 6; r++)
            {
                var π0 = Perms3[p0]; var π1 = Perms3[p1]; var π2 = Perms3[p2];
                var ρ = Perms3[r];
                double s = 0;
                for (int k = 0; k < 3; k++)
                {
                    var a0 = A[0][π0[k]];
                    var a1 = A[1][π1[k]];
                    var a2 = A[2][π2[k]];
                    var stayer = B[ρ[k]][leftover[ρ[k]]];
                    s += cost[a0, a1] + cost[a0, a2] + cost[a1, a2];
                    s += cost[stayer, a0] + cost[stayer, a1] + cost[stayer, a2];
                }
                if (s < best4)
                {
                    best4 = s;
                    localPi = new[] { π0.ToArray(), π1.ToArray(), π2.ToArray() };
                    localRho = ρ.ToArray();
                }
            }

            // Staying is a favour, so a higher balance among the stayers is better.
            var total = best3 + best4
                        - BalanceTieBreak * (balance[B[0][l0]] + balance[B[1][l1]] + balance[B[2][l2]]);
            if (total < bestTotal)
            {
                bestTotal = total;
                bestLeftover = leftover;
                bestSigma = localSigma;
                bestPi = localPi;
                bestRho = localRho;
            }
        }

        var tables = new List<int[]>();
        for (int k = 0; k < 3; k++)
            tables.Add(new[] { B[0][bestSigma[0][k]], B[1][bestSigma[1][k]], B[2][bestSigma[2][k]] });
        for (int k = 0; k < 3; k++)
        {
            var stayerTable = bestRho[k];
            tables.Add(new[]
            {
                A[0][bestPi[0][k]], A[1][bestPi[1][k]], A[2][bestPi[2][k]],
                B[stayerTable][bestLeftover[stayerTable]],
            });
        }
        return tables;
    }

    private static void Shuffle(List<int> list, Random rng)
    {
        for (int i = list.Count - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
    }
}
