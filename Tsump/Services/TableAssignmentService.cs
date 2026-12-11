using Tsump.Models;

namespace Tsump.Services;

/// <summary>
/// Assigns present players to tables of 4 (preferred) and 3. The algorithm itself lives in
/// <see cref="TableAssignmentCore"/>; this class only feeds it the stored hanchans and members.
/// </summary>
public class TableAssignmentService
{
    private readonly SessionService _sessionService;
    private readonly MemberService _memberService;

    public TableAssignmentService(SessionService sessionService, MemberService memberService)
    {
        _sessionService = sessionService;
        _memberService = memberService;
    }

    public async Task<List<TableAssignment>> AssignTables(List<Guid> presentPlayerIds, Guid? currentSessionId = null, DateTime? currentDate = null, bool currentDateExcluded = false)
    {
        var history = (await _sessionService.GetAllAsync()).Select(ToCore).ToList();
        var members = (await _memberService.GetAllAsync()).ToDictionary(m => m.Id, ToCore);

        var groups = TableAssignmentCore.Assign(
            presentPlayerIds, history, members, currentSessionId, currentDate, currentDateExcluded, Random.Shared);

        return groups
            .Select((group, i) => new TableAssignment { TableNumber = i + 1, PlayerIds = group })
            .ToList();
    }

    internal static AssignmentHanchan ToCore(Hanchan hanchan) => new(
        hanchan.Id, hanchan.Date, hanchan.StartTime, hanchan.PresentMemberIds,
        hanchan.Tables.Select(t => new AssignmentTable(t.PlayerIds, t.PlayerCount)).ToList(),
        hanchan.IsFinalized, hanchan.ExcludeFromOptimization);

    internal static AssignmentMember ToCore(Member member) => new(
        member.ExtraThreePlayerTableCount, member.HanchansBeforeRound, member.LastHanchanWasThreePlayer);

    internal static string MakeKey(Guid a, Guid b)
    {
        return string.Compare(a.ToString(), b.ToString(), StringComparison.Ordinal) < 0
            ? $"{a}_{b}"
            : $"{b}_{a}";
    }
}
