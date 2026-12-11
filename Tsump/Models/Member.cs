namespace Tsump.Models;

public class Member
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Phone { get; set; } = string.Empty;
    public DateTime JoinedDate { get; set; } = DateTime.Today;
    public bool IsActive { get; set; } = true;
    public string LeagueId { get; set; } = string.Empty;
    /// <summary>A head start in 3-player tables, in tables. 0 is neutral; positive means "treat
    /// this member as having already had that much 3-duty", negative the reverse. Fractional since
    /// the start-of-round reset writes the outgoing round's standing here (see ClubDataService) —
    /// a whole table is far too blunt for that. Hand-editable on the member form.</summary>
    public double ExtraThreePlayerTableCount { get; set; }

    // The two fields below are written only by the start-of-round reset (ClubDataService), which
    // wipes the hanchans the assignment algorithm would otherwise read them from.

    /// <summary>Hanchans played in earlier rounds. Without it every regular would look like a
    /// newcomer again after a reset and get the newcomer exemption from 3-player tables.</summary>
    public int HanchansBeforeRound { get; set; }

    /// <summary>The member's last hanchan before the reset was at a 3-player table, so "never
    /// twice in a row" still holds on their first hanchan of the new round.</summary>
    public bool LastHanchanWasThreePlayer { get; set; }
}
