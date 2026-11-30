using Lasteast.Core.Models;

namespace Lasteast.Core.Rescue;

public enum WindowsFamily { Unknown, Xp, Vista, Seven, Eight, EightOne, Ten, Eleven, Server }

public enum InstallState { Ok, Damaged, Unsupported }

public enum AccountKind { Local, Microsoft, WorkOrSchool, Domain, LocalOrDomain, Unknown }

/// <summary>A user profile on an installation. Holds names and the account type only — never credentials.</summary>
public sealed record WindowsProfile(string UserName, string Sid, AccountKind Kind, string? MicrosoftAccountHint);

public sealed record WindowsInstallation
{
    public required string Root { get; init; }
    public int? DiskNumber { get; init; }
    public int? PartitionNumber { get; init; }
    public WindowsFamily Family { get; init; }
    public string ProductName { get; init; } = "";
    public string? Build { get; init; }
    public string? DisplayVersion { get; init; }
    public string? Edition { get; init; }
    public string? ComputerName { get; init; }
    public string? JoinedDomain { get; init; }
    public bool IsRunning { get; init; }
    public bool Encrypted { get; init; }
    public string BootMode { get; init; } = "";
    public InstallState State { get; init; }
    /// <summary>Localization keys of the problems found (missing hives, kernel or boot loader).</summary>
    public IReadOnlyList<string> Problems { get; init; } = Array.Empty<string>();
    public IReadOnlyList<WindowsProfile> Profiles { get; init; } = Array.Empty<WindowsProfile>();

    public string FamilyName => Family switch
    {
        WindowsFamily.Xp => "Windows XP", WindowsFamily.Vista => "Windows Vista", WindowsFamily.Seven => "Windows 7",
        WindowsFamily.Eight => "Windows 8", WindowsFamily.EightOne => "Windows 8.1", WindowsFamily.Ten => "Windows 10",
        WindowsFamily.Eleven => "Windows 11", WindowsFamily.Server => "Windows Server", _ => "Windows",
    };
}

/// <summary>Where to look: a mounted volume that may hold Windows.</summary>
public sealed record InstallCandidate(string Root, int? DiskNumber, int? PartitionNumber, bool Encrypted, PartitionStyle DiskStyle, bool IsRunningSystem);

/// <summary>Reads files of a candidate volume (paths relative to its root).</summary>
public interface IInstallFiles
{
    bool Exists(string relativePath);
    /// <summary>Hive contents, or null when the file is missing or cannot be read.</summary>
    IRegistrySource? Hive(string relativePath);
}

/// <summary>
/// Module 39 §4 — finds Windows XP … 11 installations and their user profiles. Uses only the SOFTWARE and SYSTEM hives
/// (version, computer name, domain, profile list, account provider cache). SAM and SECURITY are never opened.
/// </summary>
public static class WindowsInstallations
{
    public const string MicrosoftAccountProvider = "{D7F9888F-E3FC-49b0-9EA6-A85B5F392A4F}";
    private const string CurrentVersion = @"Microsoft\Windows NT\CurrentVersion";

    /// <param name="encrypted">Whether a volume is BitLocker-protected (from the BitLocker status provider).</param>
    public static IEnumerable<InstallCandidate> Candidates(StorageInventory inv, Func<VolumeInfo, bool>? encrypted = null) =>
        inv.Disks.SelectMany(d => d.Partitions.Where(p => p.Volume?.DriveLetter is not null).Select(p => new InstallCandidate(
            $"{p.Volume!.DriveLetter}:\\", d.Number, p.PartitionNumber, encrypted?.Invoke(p.Volume) ?? false, d.Style, p.Volume.IsWindowsVolume)));

    /// <summary>XP keeps "system32\config" in a WINDOWS folder; names are case-insensitive on Windows.</summary>
    public static WindowsInstallation? Inspect(InstallCandidate c, IInstallFiles files, IRegistrySource? liveSoftware = null, IRegistrySource? liveSystem = null)
    {
        if (!files.Exists(@"Windows\System32") && !files.Exists(@"WINDOWS\system32")) return null;
        var problems = new List<string>();
        var software = c.IsRunningSystem && liveSoftware is not null ? liveSoftware : files.Hive(@"Windows\System32\config\SOFTWARE");
        var system = c.IsRunningSystem && liveSystem is not null ? liveSystem : files.Hive(@"Windows\System32\config\SYSTEM");
        if (software is null) problems.Add("Win.Problem.NoSoftwareHive");
        if (system is null) problems.Add("Win.Problem.NoSystemHive");
        if (!files.Exists(@"Windows\System32\ntoskrnl.exe")) problems.Add("Win.Problem.NoKernel");

        var name = software?.GetString(CurrentVersion, "ProductName") ?? "";
        var ver = software?.GetString(CurrentVersion, "CurrentVersion");
        var build = software?.GetString(CurrentVersion, "CurrentBuildNumber") ?? software?.GetString(CurrentVersion, "CurrentBuild");
        var major = software?.GetDword(CurrentVersion, "CurrentMajorVersionNumber");
        var installType = software?.GetString(CurrentVersion, "InstallationType");
        var family = Classify(ver, major, build, installType, name);
        if (family is not (WindowsFamily.Xp or WindowsFamily.Unknown) && !files.Exists(@"Windows\System32\winload.exe") && !files.Exists(@"Windows\System32\winload.efi"))
            problems.Add("Win.Problem.NoBootLoader");

        var controlSet = system?.GetDword("Select", "Current") is { } cs ? $"ControlSet{cs:D3}" : "ControlSet001";
        var computer = system?.GetString($@"{controlSet}\Control\ComputerName\ComputerName", "ComputerName");
        var domain = JoinedDomain(software, computer);
        var profiles = software is null ? new List<WindowsProfile>() : Profiles(software, domain is not null, family);
        var state = problems.Count > 0 ? InstallState.Damaged
            : family is WindowsFamily.Unknown or WindowsFamily.Server ? InstallState.Unsupported : InstallState.Ok;
        return new WindowsInstallation
        {
            Root = c.Root, DiskNumber = c.DiskNumber, PartitionNumber = c.PartitionNumber, Family = family, ProductName = name,
            Build = build, DisplayVersion = software?.GetString(CurrentVersion, "DisplayVersion") ?? software?.GetString(CurrentVersion, "CSDVersion"),
            Edition = software?.GetString(CurrentVersion, "EditionID"), ComputerName = computer, JoinedDomain = domain, IsRunning = c.IsRunningSystem,
            Encrypted = c.Encrypted, BootMode = c.DiskStyle switch { PartitionStyle.Gpt => "UEFI", PartitionStyle.Mbr => "BIOS / CSM", _ => "" },
            State = state, Problems = problems, Profiles = profiles,
        };
    }

    public static WindowsFamily Classify(string? currentVersion, uint? major, string? build, string? installationType, string productName)
    {
        if (string.Equals(installationType, "Server", StringComparison.OrdinalIgnoreCase) || productName.Contains("Server", StringComparison.OrdinalIgnoreCase))
            return WindowsFamily.Server;
        if (major == 10 || currentVersion == "6.3" && int.TryParse(build, out var b10) && b10 >= 10240)
            return int.TryParse(build, out var b) && b >= 22000 ? WindowsFamily.Eleven : WindowsFamily.Ten;
        return currentVersion switch
        {
            "5.1" or "5.2" => WindowsFamily.Xp,
            "6.0" => WindowsFamily.Vista,
            "6.1" => WindowsFamily.Seven,
            "6.2" => WindowsFamily.Eight,
            "6.3" => WindowsFamily.EightOne,
            _ => WindowsFamily.Unknown,
        };
    }

    private static string? JoinedDomain(IRegistrySource? software, string? computer)
    {
        var d = software?.GetString(@"Microsoft\Windows NT\CurrentVersion\Winlogon", "DefaultDomainName");
        if (string.IsNullOrWhiteSpace(d) || string.Equals(d, computer, StringComparison.OrdinalIgnoreCase)
            || d is "MicrosoftAccount" or "AzureAD" or "." || d.Equals("WORKGROUP", StringComparison.OrdinalIgnoreCase)) return null;
        return d;
    }

    /// <summary>Profiles of people (S-1-5-21 / S-1-12-1), with their account type from the profile list and the sign-in provider cache.</summary>
    public static List<WindowsProfile> Profiles(IRegistrySource software, bool domainJoined, WindowsFamily family)
    {
        // Microsoft accounts exist from Windows 8 on. If the sign-in cache cannot be read (permissions on a running
        // system), a profile that is not a work account is reported as "unknown" instead of guessing "local".
        var msaPossible = family is WindowsFamily.Eight or WindowsFamily.EightOne or WindowsFamily.Ten or WindowsFamily.Eleven or WindowsFamily.Unknown;
        var cacheReadable = software.SubKeys(@"Microsoft\IdentityStore\LogonCache").Count > 0;
        var msa = software.SubKeys($@"Microsoft\IdentityStore\LogonCache\{MicrosoftAccountProvider}\Sid2Name").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var list = new List<WindowsProfile>();
        foreach (var sid in software.SubKeys(@"Microsoft\Windows NT\CurrentVersion\ProfileList"))
        {
            if (!sid.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase) && !sid.StartsWith("S-1-12-1-", StringComparison.OrdinalIgnoreCase)) continue;
            var path = software.GetString($@"Microsoft\Windows NT\CurrentVersion\ProfileList\{sid}", "ProfileImagePath") ?? "";
            var user = path.Length > 0 ? path.TrimEnd('\\')[(path.TrimEnd('\\').LastIndexOf('\\') + 1)..] : sid;
            string? hint = null;
            AccountKind kind;
            if (sid.StartsWith("S-1-12-1-", StringComparison.OrdinalIgnoreCase)) kind = AccountKind.WorkOrSchool;
            else if (msa.Contains(sid))
            {
                kind = AccountKind.Microsoft;
                hint = Mask(software.GetString($@"Microsoft\IdentityStore\LogonCache\{MicrosoftAccountProvider}\Sid2Name\{sid}", "IdentityName"));
            }
            else if (msaPossible && !cacheReadable) kind = AccountKind.Unknown;
            else kind = domainJoined ? AccountKind.LocalOrDomain : AccountKind.Local;
            list.Add(new WindowsProfile(user, sid, kind, hint));
        }
        return list;
    }

    /// <summary>"anna.levi@outlook.com" → "a•••@outlook.com": enough for the owner to recognise, not a full address.</summary>
    public static string? Mask(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return null;
        var at = email.IndexOf('@');
        return at <= 0 ? email[..1] + "•••" : email[..1] + "•••" + email[at..];
    }
}

/// <summary>Finds Windows installations on the mounted volumes (Windows implementation reads hives / the live registry).</summary>
public interface IWindowsInstallationScanner
{
    IReadOnlyList<WindowsInstallation> Scan(StorageInventory inventory, Func<VolumeInfo, bool>? encrypted = null, CancellationToken ct = default);
}
