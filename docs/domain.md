# Domain model

Cross-file invariants for the weekly/tournament data hierarchy. These are the parts that are *not* obvious from reading any single file.

## People

| Type | File | Identifying fields |
|---|---|---|
| `Member` | [Tsump/Models/Member.cs](../Tsump/Models/Member.cs) | `Guid Id`, `Name`, `IsActive`, `LeagueId`, plus what the round reset carries over: `ExtraThreePlayerTableCount`, `HanchansBeforeRound`, `LastHanchanWasThreePlayer` |
| `TournamentParticipant` | [Tsump/Models/Tournament.cs](../Tsump/Models/Tournament.cs) | `Guid Id`, `Name`, `int Number`, `LeagueId` |

A player's display name differs between contexts: `Member.Name` for weekly, `"{Number}. {Name}"` for tournament (`TournamentDetail.GetParticipantDisplay`). Pass the appropriate `PlayerNameResolver` to `ScoreTable` and `TableShareActions`.

A `Member` and a `TournamentParticipant` are **not the same identity** — even a player who shows up in both has a different `Id` in each. Stored scores reference whichever Id was used when the session/tournament was created.

`Member.IsActive` exists primarily for soft-delete: a member who appears in any historical session is **deactivated** instead of deleted ([Members.razor:354-379](../Tsump/Pages/Members.razor)). Only members with zero history are hard-deleted.

## Sessions

Two parallel kinds, both containing `List<TableAssignment> Tables`:

| Kind | Container | File | Group by |
|---|---|---|---|
| Weekly | `Hanchan` | [Tsump.Shared/Models/Hanchan.cs](../Tsump.Shared/Models/Hanchan.cs) | `Date` (implicit — no parent "session" object; "hanchans on date" is `SessionService.GetAllAsync().Where(h => h.Date.Date == …)`) |
| Tournament | `TournamentSession` inside `Tournament` | [Tsump/Models/Tournament.cs](../Tsump/Models/Tournament.cs) | `Tournament.Sessions`, ordered by `SessionNumber` |

Both `Hanchan` and `TournamentSession` carry a `Guid Id`. The shared codec ([ScoringPayload.cs](../Tsump.Shared/Scoring/ScoringPayload.cs)) uses that Id as the `ContextId` in invites/results — the same payload shape works for both kinds.

**Weekly groupings have no parent object.** UI concepts like "1st hanchan of the day" are derived at view time by ordering `hanchansOnDate` by `StartTime`. There's no stored hanchan number.

`Hanchan.ExcludeFromOptimization`: per-hanchan flag, but **propagated across all hanchans on the same date** by `SaveHanchan` ([WeeklySessionPage.razor](../Tsump/Pages/WeeklySessionPage.razor)). Effectively per-date despite being stored per-hanchan.

**Hanchan start times are stored twice, on purpose.** `Tournament.StartTimes` (`List<TimeSpan?>?`, index i = hanchan i+1) is the tournament's *override*: null means "follow `ClubSettings.TournamentStartTimes`". `TournamentSession.StartTime` is the copy every consumer actually reads (printouts, guidesheets, scoring invites, rankings) and only exists once the tournament is generated. [HanchanStartTimes](../Tsump/Services/HanchanStartTimes.cs) keeps the two in step and is the **only** place either should be written: `Effective` resolves the times for hanchans 1..`SessionCount` — override, else the time already stamped on that session, else the club default — `ApplyToSessions` stamps them onto the sessions (called by `DoGenerate`), `Set` writes one hanchan, `Reset` drops the override. The stamped-session fallback is what keeps tournaments generated *before* `StartTimes` existed showing their real times rather than today's club defaults; it can't swallow a regenerate (fresh sessions carry no time), and `Reset` clears the stamps before re-applying or it would just restore what it was resetting. `Set` materialises the whole list from the effective times on first use — so the first edit freezes today's club defaults for the *other* hanchans too, rather than leaving them tracking a setting that may change later.

`TournamentSession.Id` is back-filled when missing. Stored tournaments from before the field existed deserialise with `Guid.Empty`; `TournamentService.GetAllAsync` ([TournamentService.cs](../Tsump/Services/TournamentService.cs)) assigns new Guids and re-saves on first load.

## Table assignment (weekly)

The algorithm lives in [TableAssignmentCore.cs](../Tsump/Services/TableAssignmentCore.cs) — a static class with **no app dependencies**, because the same file is compiled into the `Simulation` bench (linked in `Simulation.csproj`). `TableAssignmentService.AssignTables` only loads the stored hanchans and members and hands them over. Don't give the core a reference to `Hanchan`, `Member` or any service: the bench would stop compiling, and the point is that a replayed season runs exactly the code the app runs.

It seats present players at 4-player (preferred) and 3-player tables. Rules, in priority order:

1. **Who takes a 3-player seat: lowest balance first.** A player's *balance* is `3-player tables played + ExtraThreePlayerTableCount − expected`, in tables. *Expected* is the club's average rate (`all 3-player seats ÷ all seats` over the counted hanchans) × the hanchans the player was seated in — what they would have had at exactly the club's percentage. Balance 0 for everyone therefore means **the same percentage for everyone**, which is the yardstick a member can read off the History page. `TableAssignmentCore.Standings` is the single definition; the History page and the round carry-over call it too.
   - Until 2026-12 the ranking was the post-assignment ratio `(threes + 1) / (attended + 1)`. One more table moves that ratio least for whoever attends most, so the most loyal players were always the cheapest pick, and anyone with fewer than about four attendances was effectively exempt. Over 2026-2 and 2026-3 together the loyal core sat at a 3-player table 18–19% of their hanchans against a club average of 16.5%, and players with at most four attendances 0–3%. Balance is in tables, so it has no such attendance bias. (Before 2026-07 the ranking was the plain historical ratio, which *guaranteed* newcomers a 3-player seat.)
   - **Considered and rejected (2026-12): per-evening fair share** — crediting each hanchan with *that evening's* `3-player seats ÷ seats`, so an evening without 3-player tables adds nothing. It is the purer measure of who carried the burden when there was one, and it brings occasional players fully level (16% against 7–11% under the equal-percentage rule). But it makes a visitor who happened to come only on 3-table evenings take one in three while a regular shows one in ten, and nobody reading the % column accepts that as fair. Equal percentage fixes the overload on the regulars just as well and can be checked by any member.
   - **Free-play dates (`ExcludeFromOptimization`) stand outside the balance, in both directions.** Such an evening adds nothing to anyone's balance or to the round carry-over (`ComputeCarryOver` skips excluded hanchans), and it does not rank on `ExtraThreePlayerTableCount` either: only that evening's own hanchans count. The first hanchan is therefore a plain draw among everyone except newcomers; a second one still avoids same-evening repeats and a second 3-player table. Until 2026-12-17 the carried value did count, and since the rest of the history is filtered out it was the *only* thing to rank on: the same few players were first in line on every free-play evening of the round. The one thing a free-play hanchan does count for is `HanchansBeforeRound` / the newcomer exemption (rule 2).
2. **Not eligible unless there is no other way**, in this order of reluctance:
   - whoever sat at a 3-player table in the hanchan they attended **just before** this one — or in a *later* hanchan of the same date, so regenerating the first hanchan of an evening can't hand someone two. Hanchans on later dates are ignored. A player with no earlier hanchan this round falls back to `Member.LastHanchanWasThreePlayer`, which the round reset writes, so "never twice in a row" also holds across a reset;
   - **newcomers in their first two hanchans** (`AssignmentOptions.NewcomerHanchans`). Counted over *every* hanchan including free-play (excluded) ones, plus `Member.HanchansBeforeRound` — without that field every regular would look like a newcomer again after a reset. Newcomers come last of all: a regular sits at a 3-player table twice in a row before a newcomer gets one.
3. **Tolerance band.** Free regulars whose balance is within `DutyTolerance` (0.1 table) of the cutoff are interchangeable: which of them take the remaining 3-player seats is decided on meeting spread, jointly with the seating (swaps between a 3-player and a 4-player table are allowed only when both players are in the band). Everyone clearly below the cutoff always goes. The band is taken within whichever group the cutoff falls in — normally the free regulars, but the blocked or the newcomers when there are too few free regulars, and everybody on the first evening of a completely fresh start. (It used to exist for free regulars only; elsewhere equal balances were split by lot, and a draw by lot can seat two players at a table of three who already met in the evening's first hanchan — it did, on half of the replayed all-newcomer first evenings.) This is what breaks up the "cohorts" the strict ranking produced — regulars with identical histories came due on the same evening and had to share a 3-player table again and again (41% of pairings at 3-player tables in 2026-3 were repeats, against 19% at 4-player tables). It is kept narrow because the band has no memory: at 0.2 the same player could lose out on meeting spread several evenings in a row, and in a replay of 2026-3 a regular who was fourth in line for six seats ended the round without a single 3-player table (one of 26 regulars in one round out of eight; never at 0.1, which costs about three extra repeat pairings per round). The tolerance is in tables on purpose; a tolerance on the old ratio made fairness measurably worse. Inside the band a tiny preference for the lower balance (`BalanceTieBreak`) decides between seatings that are otherwise equal, so early in a round — nobody has met anybody — the band is not a lottery.
4. **Meeting spread**: seating minimizes pair meeting costs (`met² / min(attendance)` — convex, so each further repeat gets quadratically more expensive; a linear cost let repeats pile up on the highest-attendance players). Pairs that already met earlier the **same day** carry a flat penalty of 10, so a second hanchan of an evening avoids repeat opponents wherever the player count allows (with 8 or 12 players some repeats are mathematically forced). Search: greedy table formation + swap hill-climb, **repeated `Restarts` (10) times** with a different starting pick from the band, cheapest result wins. The pair costs are a precomputed `double[n,n]` — the search reads it millions of times and the earlier string-keyed dictionary would not have survived the restarts in WASM. (The pre-2026-12 code had a five-attempt loop that never ran a second attempt: its exit test compared the chosen pool's score with an "ideal" that was by construction the same number.)
5. **Look-ahead on the first hanchan of a date** (`AssignmentOptions.LookAheadToSecondHanchan`). From the round after 2026-3 the club plays two hanchans an evening with (nearly) the same attendance. Drawn one at a time, the first hanchan would seat together two players who are both next in line for a 3-player seat; in the second hanchan they are then *the* candidates and have to share a table of three again — the choice of who sits there is fixed by balance, so the same-day penalty cannot avoid it. Replayed on 2026-3 with two hanchans per evening that happened on one evening in five. So for the first hanchan of a date the candidate seatings (one per restart) are tried in order of cost, the hanchan that would follow each is drawn by `Assign` itself, and its same-evening repeats are added to the candidate's score; the first candidate with none wins, which is nearly always the cheapest one, so the cost is about one extra draw. Result: 2 evenings in 300 instead of 60, with fairness and season-wide meeting spread unchanged. It only applies when the layout has 3-player tables (every avoidable repeat seen was table-of-four → table-of-three) and no other hanchan exists on the date yet. A late arrival or early leaver makes the real second hanchan differ from the predicted one; the look-ahead is then a good guess, not a guarantee. With one hanchan an evening it merely chooses between first-hanchan seatings and changes nothing measurable.
   - **Second line of defence, in the later hanchan itself** (`WidenToleranceAgainstSameDayRepeats`). The club's rule is that two players meeting twice in one evening is not acceptable where it can be avoided; a turn for a 3-player table taken slightly early is, because the balance pays it back. So when a later hanchan of a date still comes out with a same-evening repeat, the search is repeated with the tolerance widened step by step (`WiderTolerances`: +0.2, +0.5, +1.0 table) and the first result with fewer repeats is taken. It covers what the look-ahead cannot: the odd evening on which none of the candidate first hanchans works out, and any evening on which someone arrives late or leaves early. The look-ahead draws its trial second hanchan *without* the widening, so that it keeps preferring first hanchans that need no bending of the turn order. Replayed with both: 0 avoidable repeats in 880 two-hanchan evenings; with the widening alone (no look-ahead) also 0, at a slightly worse balance (typical 0.34 against 0.32), which is why both exist.
6. The exactly-21-players second hanchan keeps its dedicated solver (`TryBuildSpecialCase21SecondHanchan`), which *guarantees* zero same-day repeats and no double 3-player table. Three players per evening stay at a 4-player table twice; that favour goes to a newcomer if their earlier table has one, otherwise to whoever is highest on balance (within the tolerance).

`Member.ExtraThreePlayerTableCount` is a **`double`** head start in tables: 0 is neutral, positive means "treat as having already had that much", negative the reverse. Hand-editable on the member form (step 0.1, spinner capped at ±0.5, but the form is `novalidate` so a deliberate out-of-range correction can still be typed; the `bi-question-circle` next to the label opens `ExtraThreePlayerTablesExplain`), and rewritten wholesale by the start-of-round reset (see [pages.md](pages.md#settingsrazor)). `HanchansBeforeRound` and `LastHanchanWasThreePlayer` are written **only** by that reset and are not on the form — which is why `Members.razor`'s `EditMember` copies them explicitly: the form saves a copy of the member, and a field left out of that copy is silently wiped.

The `Simulation` console project is the offline test bench:
- `dotnet run -- export.json` — walk-forward replay of a real export. The `LIVE` row is the linked core; the other rows are a parameterized copy of the algorithm as it was up to 2026-12, kept for comparison (their `opt` column measures post-ratio order, which LIVE no longer aims for).
- `--regen out.json` rewrites an export's assignments with the live algorithm for in-app comparison; `--regen2 out.json` additionally gives every regenerated evening a second hanchan (same attendance, +90 min, new Guid).
- `--no-lookahead` (any mode) switches the first-hanchan look-ahead off, for a before/after comparison with `--regen2`. Feed `--regen2` a file whose members carry `HanchansBeforeRound` (a `--chain` output will do): in a raw export from before that field existed everyone is a newcomer on the first evening, which makes that evening's 3-player seats a lottery and the look-ahead look worse than it is.
- `--chain <outDir> <runs> round1.json round2.json …` replays consecutive rounds as the app would have run them, applying the app's own carry-over (`TableAssignmentCore.ComputeCarryOver`) between them. Each run writes one importable file per round (`<round> regenerated run<N>.json`, round name suffixed `sim N`) and prints a season report: how far players ended from the club average, and the meeting spread. Judge fairness on *all rounds together* — a single round also pays back the previous one, so on its own it is not expected to look even.

Real club exports (`currentdata.json`, `*regenerated*.json`) are gitignored.

## Table assignment (tournament)

`TournamentAssignmentService.GenerateAllSessions` ([TournamentAssignmentService.cs](../Tsump/Services/TournamentAssignmentService.cs)) builds *all* hanchans at once from a fixed movement pattern (players split into remaining/+1/+2/+3 groups by their position in number order; phantoms stand in for the missing seats of 3-player tables), then post-processes: `BalanceThreePlayerDistribution`, `ReduceDuplicateMeetings`, `ApplyUniversalStartPositions`.

**Numbering contract.** `TournamentParticipant.Number` is the player's identity for the whole event — the club hands out numbered lots *before* generating, so a number must never move to another person. Generation therefore guarantees both halves:

- **Numbers survive generation.** `ApplyUniversalStartPositions` computes seat numbers 1..N from the session-1 table order and then **relabels the seats, not the people**: seat *k* is given to the participant ranked *k*-th by number. Substituting player ids across the whole schedule is a bijection, so the meeting spread and 3-player balance the earlier passes produced are unchanged (verified: the resulting meeting/3-player distributions are identical to the pre-2026-07 renumbering path for N=15…40 × 2 and 4 hanchans). Until 2026-07 the method instead wrote fresh numbers onto the participants, which reshuffled who held which number — with 30 players *all 30* came out with a different number than they went in with.
- **Session 1 seats numbers in order**: table 1 holds 1-4, table 2 holds 5-8, … and 3-player tables get the highest table *and* participant numbers. Later sessions reuse the same table numbering, ordered 4-player-first then by lowest player number.

The relabeling needs numbers that are a clean 1..N-style set: if any participant has `Number == 0` or two share a number, it falls back to the old behaviour (hand out numbers by seat). The organizer UI blocks generation while anyone is unnumbered (see [pages.md](pages.md#tournamentsrazor--tournamentparticipantsrazor--tournamentscoringsettingsrazor)), so in practice only the bench and legacy data reach the fallback.

## Tables and scores

`TableAssignment` ([Tsump.Shared/Models/Hanchan.cs](../Tsump.Shared/Models/Hanchan.cs)) holds `TableNumber`, `PlayerIds`, `AbsentPlayerIds`, and optional `TableScore`. Tables are 3 or 4 players.

**`PlayerIds` is the seating record; `ActivePlayerIds()` is who's playing.** A player who quits mid-event is added to `AbsentPlayerIds` — they stay in `PlayerIds` (so the seating, and the meeting matrix built from it, survive) but stop counting: `PlayerCount` is `PlayerIds.Count(id => !AbsentPlayerIds.Contains(id))`, so a 4-player table with one dropout becomes a 3-player table with Mr. X and 3-player Uma, with no other code needing to know. `ActivePlayerIds()` is a **method**, not a property, so System.Text.Json doesn't write it into every stored table.

Anything that means *"who is playing"* must use `ActivePlayerIds()`, not `PlayerIds` — in particular every **positionally paired** path, since a mismatch silently lands scores on the wrong people: `ScoreTable.InitializeScores`, `ScoreInviteService.BuildInviteUrl` (the QR carries three names), both `IScoreContextResolver` implementations' `PlayerNames`, `ScoreImportService.ByPosition`, the import-preview name columns, and the printed scoresheets. `PlayerIds` stays correct for the seating record: History, MeetingMatrix, the assignment generators, and the assignment exports.

**Ranking compensation for missed hanchans** (`AbsentScoringMode` + correction, [ClubSettings.cs](../Tsump/Models/ClubSettings.cs)). A dropped-out player has fewer played hanchans than everyone else; `RankingTable.BuildRankings` applies the configured policy — but **only** for hanchans where the player is in `AbsentPlayerIds`. A merely not-yet-scored table also yields an empty cell, and substituting those would corrupt mid-tournament standings, so they stay `—`. Three modes (radio buttons, not a dropdown): **Zero** (default; a missed hanchan counts 0 — identical totals to the pre-feature behaviour), **Average** (the mean of the player's *played* hanchans, recomputed on every render, so the substituted value shifts as results come in — by design), or **Excluded** (`RankingEntry.Excluded`: the player leaves the ranking entirely and is listed on an unranked, greyed line *below* it — actual scores in played columns, `—` for missed ones, no substitution and the rank numbering skips them). A signed **correction** (×1000) is added per missed hanchan on top of Zero/Average; it doesn't apply to Excluded, and the input is disabled there. Substituted cells render italic/muted on screen and in the HTML export, and with a `*` suffix in the plain-text export. Configured club-wide on Settings → Tournament, overridable per tournament on its Scoring Settings page (`Tournament.AbsentScoringMode` / `AbsentCorrection`, null = club default, same pattern as the uma overrides). Weekly rankings pass no policy and are untouched.

Marking absent is **organizer-only, tournaments-only and per table** — there is no cascade to the player's later hanchans, and the scoring app has no notion of it at all (it just receives an ordinary 3-player invite). It lives on the **table-assignment card** in [TournamentDetail.razor](../Tsump/Pages/TournamentDetail.razor)'s Assignments view — the same card that hosts swap/drag — and is deliberately **hidden until a player is selected** (the same click-select gesture swap uses): a rarely-used action shouldn't put a button on every player row. Selecting a player reveals a `person-dash` button on that row; an absent player renders struck-through with an always-visible ⟲ restore button (absent rows can't be selected, so the undo can't hide behind selection). Not gated on any scoring setting. Constraints: only while the table has four active players (two real + Mr. X isn't playable — a second dropout must be fixed by reseating) and only while the table has no scores (scores are seat-bound). The invite QR needs no special handling — it's rebuilt every time the modal opens, so it always carries the current active players.

`TableAssignment.Scanned` is organizer-side bookkeeping: "this table's invite QR has been handed out / scanned". Set from the QR modal (Enter sets, never clears — a scanner's trailing key) and the per-table card checkbox (mouse toggles), persisted with the container. It's **not** on the scoring wire payload, and the whole scanned UI is gated on `ClubSettings.EnableExternalScoring`.

`TableScore.PlayerScores` order matters: real players in `ActivePlayerIds()` order, then any virtual players at the end. `ScoreTable.InitializeScores` enforces this ordering, drops rows for players who left the table (including dropouts), and adds the virtual Mr. X for 3-player tables.

**Scores are bound to the seat, not the person.** Nothing in `PlayerScores` records who a row belongs to once written, beyond `PlayerId` — so reseating a table that already has scores would re-label them. Both pages therefore refuse to swap any player at a table where `ScoreStatusHelper.HasAnyScore(table)`; see [pages.md](pages.md#tournamentdetailrazor--weeklysessionpagerazor).

### Mr. X (the 3-player virtual fourth)

A 3-player table gets a single `PlayerScore { IsVirtual = true, VirtualName = "Mr. X" }` appended. The virtual player's `EndPoints` is **always derived**, never user-entered:

```
realDiff = Σ (real.EndPoints - real.StartingPoints + real.Loan)
mrX.EndPoints = mrX.StartingPoints - realDiff
```

so the sum of differences across all four `PlayerScore` rows is zero. (Real players' `Penalty` is deliberately excluded — a penalty isn't a point transfer.)

**The derivation is never trusted from storage.** `ScoreTable.DeriveVirtualEnd` runs on every edit, at the tail of `InitializeScores`, and in `ScoreTable.OnParametersSet` — the last one matters because the `Table` parameter is re-pointed at freshly-deserialised objects after every save/import/reload, and a stored Mr. X value can predate a later edit. Deriving on parameter-set means a stale number can't reach the screen. `ScoreImportService.ApplyAsync` ([ScoreImportService.cs](../Tsump/Services/ScoreImportService.cs)) calls it too, so manual entry and imported results produce identical Mr. X values.

The *persistence* side of the same problem: `OnScoresComplete` only fires on a fully-filled, balanced table, so an edit that blanks or unbalances a score was never written and reload resurrected the old numbers. `ScoreTable.OnScoresChanged` fires after **every** edit and is wired to a plain save on both pages — on WeeklySessionPage deliberately to `PersistScoresOnly`, *not* `SaveScores`, because the latter re-reads storage and re-points `tables` at new objects, which mid-typing would churn the inputs under the caret.

### Uma

`ScoreTable.CalculateUma` ([ScoreTable.razor:561](../Tsump.Shared/Components/ScoreTable.razor)) only fires when all `EndPoints` are filled AND the differences sum to zero. Ranking is by `Difference` descending; **ties get averaged Uma** across the tied positions.

Weekly Uma is from `ClubSettings.WeeklyUma{3,4}Players`. Tournament Uma is from `Tournament.Uma{3,4}Players` if set, otherwise **falls back to weekly settings** — see [TournamentScoreContextResolver.cs](../Tsump/Services/TournamentScoreContextResolver.cs). Same fallback rule applies to `StartingPoints`.

### Score-status classification

`ScoreStatusHelper.TableIsComplete(table)` is the single-table predicate (all real `EndPoints` set + differences sum to 0); `TablesAreComplete` delegates to it. Used by the table-nav strip to colour a Scores-view button green per table (see [styles.md](styles.md#table-nav-strip)). `HasAnyScore(table)` is the single-table "any real `EndPoints` set" predicate — `TablesHaveAnyScore` delegates to it, and it doubles as the *don't reseat this table* test for the swap UI.

[ScoreStatusHelper.cs](../Tsump/Services/ScoreStatusHelper.cs) classifies a hanchan/session against its later siblings:

| Status | Rule | Tab class |
|---|---|---|
| `Normal` | No scores anywhere | (none) |
| `Partial` | This entry has some real `EndPoints` filled but not all | `bg-warning text-dark` |
| `Complete` | All tables have all `EndPoints` and sum-of-differences = 0 | `bg-success text-white` |
| `Stale` | This entry isn't Complete AND a later sibling has any score | `bg-danger text-white` |

**Stale beats Partial.** A hanchan with some scores but missing the rest, where a later hanchan already has scores, is Stale (red), not Partial (yellow). The rationale: a stale hanchan was likely abandoned mid-entry and needs attention before the user keeps going chronologically.

`ScoreStatusHelper.Aggregate` collapses a list of per-entry statuses for the "All Scores" tab: all-Complete → Complete; any-Stale → Stale; any-other-non-Normal → Partial; else Normal.

Tab badges show on both the per-hanchan/session tabs and the "Scores" tab. The question-mark explainer icon is on the Scores / All Scores tabs only — **never on per-hanchan tabs**.

Unselected tab fading: `ScoreStatusHelper.TabStyle(isActive)` returns `--bs-bg-opacity: 0.4` for inactive coloured tabs and empty for active. Bootstrap 5.3 honours that custom property on `bg-*` utilities so only the background dims, not the text.

## Storage

| Service | Storage key | What it persists |
|---|---|---|
| `MemberService` | `tsump_members` | `List<Member>` |
| `SessionService` | `tsump_sessions` | `List<Hanchan>` |
| `TournamentService` | `tsump_tournaments` | `List<Tournament>` |
| `SettingsService` | `tsump_settings` | single `ClubSettings` |
| `ScanLogService` | `tsump_scan_log` | `List<ScanLogEntry>` (import-capture diagnostics; newest-first, capped at 200, only written when `ClubSettings.EnableScanLogging`) |

All `GetAllAsync` calls deserialise fresh — see the **stale-reference** gotcha in [CLAUDE.md](../CLAUDE.md). All Save* calls re-read the full list, replace the entry by Id, write back.
