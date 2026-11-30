namespace Lasteast.Core.Rescue;

/// <summary>One supported way to regain access, with what it costs (files, encryption, apps).</summary>
public sealed record RecoveryMethod(string Id, string TitleKey, string StepsKey, string ImpactKey, string? Link, bool NeedsBackupFirst);

/// <summary>A row of the compatibility table (Module 39 §6).</summary>
public sealed record CompatibilityRow(WindowsFamily Family, string Name, string AssistanceKey);

/// <summary>
/// Module 39 §5 — the account recovery wizard's knowledge: which Microsoft-supported methods apply to an account type
/// on a Windows version. Guidance only: nothing here changes, bypasses or reads a password.
/// </summary>
public static class AccountRecovery
{
    public static readonly RecoveryMethod MsaReset = new("msa", "Acc.Msa.Title", "Acc.Msa.Steps", "Acc.Impact.None", "https://account.live.com/password/reset", false);
    public static readonly RecoveryMethod Pin = new("pin", "Acc.Pin.Title", "Acc.Pin.Steps", "Acc.Impact.None", null, false);
    public static readonly RecoveryMethod Local = new("local", "Acc.Local.Title", "Acc.Local.Steps", "Acc.Impact.LocalReset", null, false);
    public static readonly RecoveryMethod ResetDisk = new("reset-disk", "Acc.ResetDisk.Title", "Acc.ResetDisk.Steps", "Acc.Impact.None", null, false);
    public static readonly RecoveryMethod OtherAdmin = new("other-admin", "Acc.OtherAdmin.Title", "Acc.OtherAdmin.Steps", "Acc.Impact.LocalReset", null, false);
    public static readonly RecoveryMethod Work = new("work", "Acc.Work.Title", "Acc.Work.Steps", "Acc.Impact.None", "https://aka.ms/sspr", false);
    public static readonly RecoveryMethod Domain = new("domain", "Acc.Domain.Title", "Acc.Domain.Steps", "Acc.Impact.None", null, false);
    public static readonly RecoveryMethod BitLocker = new("bitlocker", "Acc.BitLocker.Title", "Acc.BitLocker.Steps", "Acc.Impact.Encryption", "https://aka.ms/myrecoverykey", false);
    public static readonly RecoveryMethod Reset = new("reset", "Acc.Reset.Title", "Acc.Reset.Steps", "Acc.Impact.Reset", null, true);
    public static readonly RecoveryMethod Reinstall = new("reinstall", "Acc.Reinstall.Title", "Acc.Reinstall.Steps", "Acc.Impact.Reinstall", "https://www.microsoft.com/software-download", true);
    public static readonly RecoveryMethod Legacy = new("legacy", "Acc.Legacy.Title", "Acc.Legacy.Steps", "Acc.Impact.Reinstall", null, true);

    public static IReadOnlyList<CompatibilityRow> Compatibility { get; } = new[]
    {
        new CompatibilityRow(WindowsFamily.Xp, "Windows XP", "Acc.Compat.Xp"),
        new CompatibilityRow(WindowsFamily.Vista, "Windows Vista", "Acc.Compat.Vista"),
        new CompatibilityRow(WindowsFamily.Seven, "Windows 7", "Acc.Compat.Seven"),
        new CompatibilityRow(WindowsFamily.Eight, "Windows 8", "Acc.Compat.Eight"),
        new CompatibilityRow(WindowsFamily.EightOne, "Windows 8.1", "Acc.Compat.Eight"),
        new CompatibilityRow(WindowsFamily.Ten, "Windows 10", "Acc.Compat.Ten"),
        new CompatibilityRow(WindowsFamily.Eleven, "Windows 11", "Acc.Compat.Ten"),
    };

    /// <summary>Supported methods for an account type on a Windows version, least disruptive first; reset/reinstall last.</summary>
    public static IReadOnlyList<RecoveryMethod> MethodsFor(WindowsFamily family, AccountKind kind, bool encrypted)
    {
        var modern = family is WindowsFamily.Ten or WindowsFamily.Eleven;
        var hasMsa = family is WindowsFamily.Eight or WindowsFamily.EightOne || modern;
        var list = new List<RecoveryMethod>();
        if (encrypted) list.Add(BitLocker);
        switch (kind)
        {
            case AccountKind.Microsoft when hasMsa:
                list.Add(MsaReset);
                if (modern) list.Add(Pin);
                break;
            case AccountKind.WorkOrSchool:
                list.Add(Work);
                break;
            case AccountKind.Domain:
                list.Add(Domain);
                break;
            case AccountKind.LocalOrDomain:
                list.Add(Domain);
                list.Add(LocalFor(family));
                list.Add(OtherAdmin);
                break;
            case AccountKind.Local:
                list.Add(LocalFor(family));
                list.Add(OtherAdmin);
                break;
            default: // unknown: show every account type's first step
                if (hasMsa) list.Add(MsaReset);
                list.Add(LocalFor(family));
                list.Add(Work);
                break;
        }
        if (family is WindowsFamily.Xp or WindowsFamily.Vista or WindowsFamily.Seven) list.Add(Legacy);
        else if (family is not WindowsFamily.Unknown) list.Add(Reset);
        list.Add(Reinstall);
        return list.Distinct().ToList();
    }

    /// <summary>Local accounts: security questions only exist on Windows 10 1803+ and 11; earlier versions rely on a reset disk.</summary>
    private static RecoveryMethod LocalFor(WindowsFamily family) => family is WindowsFamily.Ten or WindowsFamily.Eleven ? Local : ResetDisk;
}
