namespace Shiftbar;

/// The panel's colours as plain figures (0xRRGGBB), dark or light: the one table the Windows panel and the Mac's are painted from.
internal sealed record Tones
{
    /// Where a meter turns amber, and where red.
    public const double WarnPct = 75, FullPct = 95;
    /// Where a notification says that an account is nearly used up.
    public const double AlertPct = 80;
    public required bool IsDark { get; init; }
    public required int Back { get; init; }
    public required int Card { get; init; }
    public required int Text { get; init; }
    public required int Muted { get; init; }
    public required int Faint { get; init; }
    public required int Ok { get; init; }
    public required int Frame { get; init; }
    public required int Popup { get; init; }
    public required int Warn { get; init; }
    public required int Critical { get; init; }
    public required int Lamp { get; init; }
    public required int TileEdge { get; init; }
    public required int Soft { get; init; }
    public required int Badge { get; init; }
    public required int Core { get; init; }
    public required int OtherCore { get; init; }
    public required int Alarm { get; init; }
    public required int OnAlarm { get; init; }
    public required int Trough { get; init; }
    public required int Trough2 { get; init; }
    public required int OnFill { get; init; }
    public required int Hot { get; init; }
    public required int OnSlab { get; init; }
    public required int Lifted { get; init; }
    public required int LiftedOn { get; init; }
    public required int Box { get; init; }
    public required int BoxEdge { get; init; }
    public required int SwitchOn { get; init; }
    public required int KnobOff { get; init; }
    public required int LoudGround { get; init; }
    public required int LoudSoft { get; init; }
    public required int OnLoud { get; init; }
    public required int Claude { get; init; }
    public required int Codex { get; init; }
    public required int Agy { get; init; }
    public required int Grok { get; init; }
    /// How much of an account is used, in green, amber and red: of the one in use, and of one that rests.
    public required int[] Used { get; init; }
    public required int[] Rests { get; init; }

    public static readonly Tones Dark = new()
    {
        IsDark = true, Back = 0x121213, Card = 0x1C1C1E, Text = 0xF2F2F3, Muted = 0x9898A0, Faint = 0x6A6A73, Ok = 0x46C98B, Frame = 0x303034, Popup = 0x242427,
        Warn = 0xF2B344, Critical = 0xFF6B74, Lamp = 0xF2B344, TileEdge = 0x2A2A2D, Soft = 0xC4C4CA, Badge = 0x1F1F22, Core = 0x2B2B2F, OtherCore = 0x55555C,
        Alarm = 0xFFC53D, OnAlarm = 0x1A1400, Trough = 0x202022, Trough2 = 0x2E2E31, OnFill = 0xF2F2F4, Hot = 0xFFE08A, OnSlab = 0x17110D, Lifted = 0x2E2E33,
        LiftedOn = 0x46464D, Box = 0x121213, BoxEdge = 0x4A4A50, SwitchOn = 0x1D5A40, KnobOff = 0x8A8A93, LoudGround = 0x51222A, LoudSoft = 0xE9B6BA, OnLoud = 0x1A0507,
        Claude = 0xE58A66, Codex = 0xF08FC0, Agy = 0x79A8FF, Grok = 0xB79BFF, Used = [0x1D5A40, 0x855A0B, 0xB3323D], Rests = [0x193428, 0x4B360F, 0x51222A],
    };

    // On paper the amber and red are deepened: they are text too, and must read at 4.5:1.
    public static readonly Tones Light = new()
    {
        IsDark = false, Back = 0xF3F3F4, Card = 0xFFFFFF, Text = 0x18181B, Muted = 0x64646C, Faint = 0x96969E, Ok = 0x0F8A5F, Frame = 0xD9D9DC, Popup = 0xFBFBFC,
        Warn = 0x945C00, Critical = 0xC42B3A, Lamp = 0xE09400, TileEdge = 0xE3E3E6, Soft = 0x45454C, Badge = 0xE6E6E9, Core = 0xE2E2E6, OtherCore = 0xB4B4BC,
        Alarm = 0xFFC94D, OnAlarm = 0x1A1400, Trough = 0xFFFFFF, Trough2 = 0xE9E9EC, OnFill = 0x45454C, Hot = 0x6B4000, OnSlab = 0xFFFFFF, Lifted = 0xEDEDF0,
        LiftedOn = 0xD9D9DE, Box = 0xFFFFFF, BoxEdge = 0xB4B4BC, SwitchOn = 0x2C8A60, KnobOff = 0x7E7E86, LoudGround = 0xFADCDE, LoudSoft = 0x7C3038, OnLoud = 0xFFFFFF,
        Claude = 0xB4532F, Codex = 0xB83A80, Agy = 0x1F5FD0, Grok = 0x6E45C9, Used = [0xA6E0C2, 0xF6D183, 0xF4A5AA], Rests = [0xDAF1E5, 0xFBEBC8, 0xFADCDE],
    };
}
