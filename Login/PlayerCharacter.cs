using LoginServer.Data;

namespace LoginServer.Login;

/// <summary>
/// The identity one connection is playing. One per zone session (see <c>ZoneSession.Character</c>)
/// and one per login endpoint.
///
/// <para>
/// <b>The defaults are load-bearing.</b> <c>new PlayerCharacter()</c> is the legacy placeholder —
/// name "Survivor", id <c>0xf3021b3a10d46e8c</c>, head type 1, no scrap — and it is what
/// <c>Program.cs</c> hands to every <c>--dump-*</c> mode. Every dump diff in the wave protocol is
/// measured against packets built from this object, so changing a default here changes six
/// instruments at once. Round 21 added mutable head type, gender and scrap; all three keep their
/// pre-existing values as the default precisely so the dumps do not move.
/// </para>
/// </summary>
internal sealed class PlayerCharacter
{
    public ulong CharacterId { get; set; } = CharacterRoster.LegacyCharacterId;

    public uint ServerId { get; } = 1;

    public string Name { get; set; } = "Survivor";

    /// <summary>1..6, the reference's <c>Characters</c> enum. Was read-only and always 1.</summary>
    public uint HeadType { get; set; } = 1;

    /// <summary>As sent in CharacterCreateRequest. 1 for the legacy male placeholder.</summary>
    public uint Gender { get; set; } = 1;

    /// <summary>
    /// The account this character belongs to, or empty when identity was minted per endpoint
    /// (<c>AccountStore.Enabled == false</c>, or a client that never came through our login).
    /// </summary>
    public string AccountKey { get; set; } = string.Empty;

    /// <summary>
    /// Scrapyard balance, read by <c>ZoneSendSelf</c>'s <c>unknownArray19</c>. Zero on the
    /// placeholder, which is what keeps the onlogin dump byte-identical.
    /// </summary>
    public uint Scrap { get; set; }

    public CharacterAppearance Appearance => CharacterAppearance.For(HeadType, Gender);

    /// <summary>
    /// <b>The gender every mesh name on this character's body is resolved with</b> — 1 male,
    /// 2 female, derived from <see cref="CharacterAppearance.ActorModelId"/> and therefore from
    /// the very model the client draws the BASE BODY from.
    ///
    /// <para>
    /// Round 22, and the whole point of the fix: the user's female character had a female base
    /// actor (<c>SurvivorFemale_Skin_01.adr</c>) and male attachments, which is what an empty
    /// attachment group is. Reading the gender off the actor model rather than off the stored
    /// create-packet field makes that pairing unrepresentable. Reference:
    /// <c>basefullcharacter.ts:61</c>. See <see cref="GenderModels"/>.
    /// </para>
    /// </summary>
    public uint ModelGender => GenderModels.GenderOf(Appearance.ActorModelId);

    public string HeadActor => Appearance.ActorModelId switch
    {
        9240 => "SurvivorMale_Head_01.adr",
        9474 => "SurvivorFemale_Head_03.adr",
        _ => string.Empty,
    };

    public string HairModel => Appearance.ActorModelId switch
    {
        9240 => "SurvivorMale_Hair_MediumMessy.adr",
        9474 => "SurvivorFemale_Hair_ShortMessy.adr",
        _ => string.Empty,
    };

    /// <summary>Builds the wire identity for a stored character.</summary>
    public static PlayerCharacter From(CharacterRecord record, string accountKey) => new()
    {
        CharacterId = record.CharacterId,
        Name = record.Name,
        HeadType = record.HeadType,
        Gender = record.Gender,
        Scrap = record.Scrap,
        AccountKey = accountKey,
    };
}
