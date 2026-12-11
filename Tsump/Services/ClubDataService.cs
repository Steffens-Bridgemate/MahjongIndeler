using System.Text;
using System.Text.Json;
using Microsoft.JSInterop;
using Tsump.Models;

namespace Tsump.Services;

/// <summary>One member the new round will keep, and what it writes to their record.</summary>
/// <param name="ThreeTables">3-player tables played in the outgoing round.</param>
/// <param name="Expected">The 3-player tables they would have had at the club's average rate.</param>
/// <param name="CarriedIn">The head start they entered the outgoing round with.</param>
/// <param name="Value">What <see cref="Member.ExtraThreePlayerTableCount"/> becomes: the balance
/// (tables + carried in − expected), rounded and capped.</param>
public record ThreePlayerCarryOver(
    Guid MemberId, string Name, int ThreeTables, int SessionsAttended, double Expected,
    double CarriedIn, double Value, int HanchansBeforeRound, bool LastHanchanWasThreePlayer);

/// <summary>What <see cref="ClubDataService.StartNewRoundAsync"/> is about to do to the roster.
/// Computed up front so the Settings page can show it before the user commits.</summary>
/// <param name="NewCompetition">A new competition instead of a new round: the 3-player standing
/// is not carried over, so every <see cref="ThreePlayerCarryOver.Value"/> is 0.</param>
public record NewRoundPlan(
    IReadOnlyList<Member> RemovedMembers,
    IReadOnlyList<ThreePlayerCarryOver> ThreePlayerCarryOvers,
    bool NewCompetition = false)
{
    /// <summary>Members who sat at 3-player tables more than their share: they start the new
    /// round further back in the queue.</summary>
    public IReadOnlyList<ThreePlayerCarryOver> Ahead =>
        ThreePlayerCarryOvers.Where(c => c.Value > 0).ToList();

    /// <summary>Members who sat at them less than their share: they start nearer the front.</summary>
    public IReadOnlyList<ThreePlayerCarryOver> Behind =>
        ThreePlayerCarryOvers.Where(c => c.Value < 0).OrderBy(c => c.Value).ThenBy(c => c.Name).ToList();
}

/// <summary>Whole-club operations that span several stores: the backup export and the
/// start-of-round reset that builds on it. Both live here rather than on a page because the
/// export is used from two places (Data management, and the new-round flow in Settings) and the
/// reset writes to four stores in an order that matters.</summary>
public class ClubDataService
{
    private readonly MemberService _members;
    private readonly SessionService _sessions;
    private readonly SettingsService _settings;
    private readonly TournamentService _tournaments;
    private readonly IJSRuntime _js;

    // Deliberately not translated: the backup filename should read the same whoever exported it.
    private const string LastKnownDataSuffix = "Last known data";

    public ClubDataService(MemberService members, SessionService sessions, SettingsService settings,
                           TournamentService tournaments, IJSRuntime js)
    {
        _members = members;
        _sessions = sessions;
        _settings = settings;
        _tournaments = tournaments;
        _js = js;
    }

    /// <summary>Serialises the whole club dataset and hands it to the browser as a download.
    /// Returns the filename used. <paramref name="filenamePrefix"/> replaces the default prefix
    /// (the competition period); the date-time suffix is always appended.</summary>
    public async Task<string> ExportAsync(string? filenamePrefix = null)
    {
        var members = await _members.GetAllAsync();
        var sessions = await _sessions.GetAllAsync();
        var settings = await _settings.GetAsync();
        var tournaments = await _tournaments.GetAllAsync();

        // The primary language is a local UI preference, not shared club data — strip it from the
        // export so importing a club file never changes the importer's language. (settings is a
        // throwaway copy from GetAsync, so mutating it here is safe.)
        var competitionPeriod = settings.CompetitionPeriod;
        settings.PrimaryLanguage = "";

        var exportData = new
        {
            ExportDate = DateTime.Now.ToString("o"),
            AppName = "Tsumo!",
            Members = members,
            Sessions = sessions,
            Settings = settings,
            Tournaments = tournaments
        };

        var json = JsonSerializer.Serialize(exportData, new JsonSerializerOptions { WriteIndented = true });
        var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(json));

        var prefix = filenamePrefix
            ?? (string.IsNullOrWhiteSpace(competitionPeriod) ? "tsumo-export" : competitionPeriod.Trim());
        var filename = $"{prefix}-{DateTime.Now:yy-MMdd-HHmm}.json";
        await _js.InvokeVoidAsync("downloadFile", filename, base64);
        return filename;
    }

    /// <summary>What starting a new round would do to the roster: which members disappear, and what
    /// head start each survivor carries into the new round. Read-only — the Settings page shows this
    /// as the preview, and <see cref="StartNewRoundAsync"/> recomputes it to do the same for real.</summary>
    public async Task<NewRoundPlan> BuildNewRoundPlanAsync(bool newCompetition = false)
    {
        return BuildNewRoundPlan(await _members.GetAllAsync(), await _sessions.GetAllAsync(), newCompetition);
    }

    private static NewRoundPlan BuildNewRoundPlan(List<Member> members, List<Hanchan> sessions, bool newCompetition)
    {
        var removed = members.Where(m => !m.IsActive).OrderBy(m => m.Name).ToList();
        var retained = members.Where(m => m.IsActive).ToList();

        if (retained.Count == 0)
            return new NewRoundPlan(removed, Array.Empty<ThreePlayerCarryOver>(), newCompetition);

        // The carry-over is the quantity the assignment algorithm itself ranks on, in the unit it
        // is added back in (tables), so the wipe keeps the standing instead of forgetting it.
        // Computed by the algorithm's own code — see TableAssignmentCore.ComputeCarryOver.
        var carried = TableAssignmentCore.ComputeCarryOver(
            retained.ToDictionary(m => m.Id, TableAssignmentService.ToCore),
            sessions.Select(TableAssignmentService.ToCore).ToList());

        var carryOvers = retained
            .Select(m =>
            {
                var c = carried[m.Id];
                // A new competition wipes the 3-player standing — the balance and "never twice in
                // a row" — but not the hanchan count: that is about the person, and someone who
                // has played for years does not become a newcomer because a competition starts.
                return new ThreePlayerCarryOver(
                    m.Id, m.Name, c.ThreeTables, c.Attended, c.Expected, c.CarriedIn,
                    newCompetition ? 0 : c.Value, c.HanchansBeforeRound,
                    !newCompetition && c.LastHanchanWasThreePlayer);
            })
            .OrderByDescending(c => c.Value)
            .ThenBy(c => c.Name)
            .ToList();

        return new NewRoundPlan(removed, carryOvers, newCompetition);
    }

    /// <summary>Starts a new competition round: exports the current data as a backup, renames the
    /// competition period, drops the inactive members, rewrites what every remaining member carries
    /// into the new round from <see cref="BuildNewRoundPlanAsync"/>, and clears every hanchan and
    /// tournament. Returns the backup's filename. The export runs first and everything after it is
    /// irreversible — that file is the only way back. With <paramref name="newCompetition"/> the
    /// same happens, except that nobody carries a 3-player standing into it.</summary>
    public async Task<string> StartNewRoundAsync(string roundName, bool newCompetition = false)
    {
        var settings = await _settings.GetAsync();
        var members = await _members.GetAllAsync();
        var plan = BuildNewRoundPlan(members, await _sessions.GetAllAsync(), newCompetition);

        // Named after the round that is *ending* — it holds that round's last known state.
        var outgoing = string.IsNullOrWhiteSpace(settings.CompetitionPeriod)
            ? LastKnownDataSuffix
            : $"{settings.CompetitionPeriod.Trim()} {LastKnownDataSuffix}";
        var backupFilename = await ExportAsync(outgoing);

        settings.CompetitionPeriod = roundName.Trim();
        await _settings.SaveAsync(settings);

        // Written for every survivor — the outgoing round's own head start is spent (it is folded
        // into the new value), so anyone the plan puts at 0 must actually be reset to 0.
        var carryOvers = plan.ThreePlayerCarryOvers.ToDictionary(c => c.MemberId);
        var retained = members.Where(m => m.IsActive).ToList();
        foreach (var member in retained)
        {
            var carry = carryOvers[member.Id];
            member.ExtraThreePlayerTableCount = carry.Value;
            member.HanchansBeforeRound = carry.HanchansBeforeRound;
            member.LastHanchanWasThreePlayer = carry.LastHanchanWasThreePlayer;
        }
        await _members.ReplaceAllAsync(retained);

        await _sessions.DeleteAllAsync();
        await _tournaments.DeleteAllAsync();

        return backupFilename;
    }
}
