using Lasteast.Core.Rescue;
using System.Collections.ObjectModel;
using Lasteast.Core.Backup;
using Lasteast.Core.Boot;
using Lasteast.Core.Localization;
using Lasteast.Core.Models;
using Lasteast.Core.Operations;
using Lasteast.Presentation.Mvvm;
using Lasteast.Presentation.Services;
using static Lasteast.Presentation.ViewModels.Text;

namespace Lasteast.Presentation.ViewModels;

public sealed record BcdRow(string Type, string Description, string Identifier, string Device, string Path,
    RelayCommand? SetDefaultCommand = null, RelayCommand? MoveUpCommand = null, RelayCommand? MoveDownCommand = null, RelayCommand? RenameCommand = null,
    bool IsDefault = false, bool IsBootEntry = false);
public sealed record MbrBackupChoice(string Title, string? Folder)
{
    public override string ToString() => Title;
}

public sealed record BackupRow(string Title, string Detail, RelayCommand RestoreCommand);

/// <summary>Boot recovery (spec module "Boot Recovery") and the rescue media builder.</summary>
public sealed class BootRecoveryPageViewModel : PageViewModel
{
    private readonly IBootTools _boot;
    private readonly IRescueMediaBuilder _rescue;
    private readonly OperationQueue _queue;
    private readonly IShellService _shell;
    private readonly string _backupRoot;
    private readonly Action _openPending;
    private StorageInventory? _inv;
    private string? _status;
    private bool _building;
    private CancellationTokenSource? _cts;

    public BootRecoveryPageViewModel(IBootTools boot, IRescueMediaBuilder rescue, OperationQueue queue, IShellService shell, string backupRoot, Action openPending)
    {
        _boot = boot;
        _rescue = rescue;
        _queue = queue;
        _shell = shell;
        _backupRoot = backupRoot;
        _openPending = openPending;
        void Err(Exception ex) => Status = ex is OperationFailedException o ? Loc.Instance.Format(o.Key, o.Detail ?? "") : ex.Message;
        LoadBcdCommand = new AsyncRelayCommand(LoadBcdAsync, Err);
        ExportBcdCommand = new AsyncRelayCommand(async () =>
        {
            var f = await _boot.ExportBcdAsync(DocumentsFolder("BCD"));
            Status = Loc.Instance.Format("Boot.Exported", f);
            _shell.RevealFile(f);
        }, Err);
        ListEspCommand = new AsyncRelayCommand(async () =>
        {
            EspFiles.Clear();
            foreach (var (p, size) in (await _boot.ListEspAsync()).OrderBy(x => x.Path)) EspFiles.Add($"{p}  ·  {Size((ulong)size)}");
            Status = Loc.Instance.Format("Boot.EspCount", EspFiles.Count);
        }, Err);
        BackupEspCommand = new AsyncRelayCommand(async () =>
        {
            var folder = Path.Combine(DocumentsFolder("ESP"), DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            var n = await _boot.BackupEspAsync(folder);
            Status = Loc.Instance.Format("Boot.EspSaved", n, folder);
            _shell.OpenFolder(folder);
        }, Err);
        RepairCommand = new RelayCommand(() =>
        {
            var win = _inv?.Disks.FirstOrDefault(d => d.IsWindowsDisk);
            if (win is null) { Status = L("Mig.NoWindows"); return; }
            var r = _queue.TryAdd(new RepairBootOp(win.Number));
            if (r.Any(i => i.IsError)) Status = string.Join(" ", r.Where(i => i.IsError).Select(OperationText.Issue)); else _openPending();
        });
        BuildIsoCommand = new AsyncRelayCommand(BuildIsoAsync, ex => { Err(ex); Building = false; });
        CreateUsbCommand = new AsyncRelayCommand(CreateUsbAsync, ex => { Err(ex); Building = false; });
        InstallRescuePcCommand = new AsyncRelayCommand(InstallRescuePcAsync, ex => { Err(ex); Building = false; _ = LoadRescuePcAsync(); });
        RemoveRescuePcCommand = new AsyncRelayCommand(RemoveRescuePcAsync, ex => { Err(ex); Building = false; _ = LoadRescuePcAsync(); });
        RestartRescuePcCommand = new AsyncRelayCommand(RestartRescuePcAsync, Err);
        foreach (var c in RescueComponents.Full.Except(RescueComponents.Standard))
            CustomComponents.Add(new ComponentChoice(c));
        _err = Err;
        SetTimeoutCommand = new AsyncRelayCommand(async () =>
        {
            if (!int.TryParse(_timeout, out var t) || t is < 0 or > 999) { Status = L("Editor.InvalidSize"); return; }
            if (!_shell.Confirm(L("Boot.EditTitle"), Loc.Instance.Format("Boot.ConfirmTimeout", t))) return;
            var b = await _boot.SetTimeoutAsync(t);
            Status = Loc.Instance.Format("Boot.Edited", b);
        }, Err);
        CheckEspCommand = new AsyncRelayCommand(async () =>
        {
            var files = await _boot.ListEspAsync();
            var (missing, fallback) = EspAnalyzer.Check(files.Select(f => f.Path));
            int esps = _inv?.Disks.Sum(d => d.Partitions.Count(p => p.Role == PartitionRole.EfiSystem)) ?? 0;
            EspReport = (missing.Count == 0 ? L("Boot.EspOk") : Loc.Instance.Format("Boot.EspMissing", string.Join(", ", missing)))
                        + " " + L(fallback ? "Boot.EspFallbackYes" : "Boot.EspFallbackNo")
                        + (esps > 1 ? " " + Loc.Instance.Format("Boot.EspMultiple", esps) : "");
        }, Err);
        RestoreEspCommand = new AsyncRelayCommand(async () =>
        {
            if (_shell.PickFolder() is not { } folder) return;
            if (!_shell.Confirm(L("Boot.EditTitle"), Loc.Instance.Format("Boot.ConfirmRestoreEsp", folder))) return;
            var n = await _boot.RestoreEspAsync(folder);
            Status = Loc.Instance.Format("Boot.EspRestored", n);
        }, Err);
        LoadWinReCommand = new AsyncRelayCommand(async () =>
        {
            var w = await _boot.WinReAsync();
            WinReText = w.Enabled is null ? L("Boot.WinReUnknown") : Loc.Instance.Format(w.Enabled == true ? "Boot.WinReOn" : "Boot.WinReOff", w.Location ?? "—");
        }, Err);
        EnableWinReCommand = new AsyncRelayCommand(() => SetWinReAsync(true), Err);
        DisableWinReCommand = new AsyncRelayCommand(() => SetWinReAsync(false), Err);
        RepairMbrCommand = new RelayCommand(() =>
        {
            if (_mbrDisk is not { } d) { Status = L("LostP.PickDisk"); return; }
            var r = _queue.TryAdd(new RepairMbrOp(d.Number, _mbrBackup?.Folder));
            if (r.Any(i => i.IsError)) Status = string.Join(" ", r.Where(i => i.IsError).Select(OperationText.Issue)); else _openPending();
        });
        CancelBuildCommand = new RelayCommand(() => _cts?.Cancel());
    }

    private Action<Exception> _err = _ => { };
    private string _timeout = "30";
    private string? _espReport, _winRe;
    private DiskChoice? _mbrDisk;
    private MbrBackupChoice? _mbrBackup;
    public string TimeoutText { get => _timeout; set => Set(ref _timeout, value); }
    public string? EspReport { get => _espReport; private set { Set(ref _espReport, value); OnPropertyChanged(nameof(HasEspReport)); } }
    public bool HasEspReport => !string.IsNullOrEmpty(_espReport);
    public string? WinReText { get => _winRe; private set => Set(ref _winRe, value); }
    public AsyncRelayCommand SetTimeoutCommand { get; }
    public AsyncRelayCommand CheckEspCommand { get; }
    public AsyncRelayCommand RestoreEspCommand { get; }
    public AsyncRelayCommand LoadWinReCommand { get; }
    public AsyncRelayCommand EnableWinReCommand { get; }
    public AsyncRelayCommand DisableWinReCommand { get; }
    public RelayCommand RepairMbrCommand { get; }
    public ObservableCollection<DiskChoice> MbrDisks { get; } = new();
    public ObservableCollection<MbrBackupChoice> MbrBackups { get; } = new();
    public DiskChoice? MbrDisk { get => _mbrDisk; set { if (Set(ref _mbrDisk, value)) FillMbrBackups(); } }
    public MbrBackupChoice? MbrBackup { get => _mbrBackup; set => Set(ref _mbrBackup, value); }

    private void FillMbrBackups()
    {
        MbrBackups.Clear();
        MbrBackups.Add(new MbrBackupChoice(L("Boot.MbrBootsect"), null));
        var disk = _inv?.Disks.FirstOrDefault(d => d.Number == _mbrDisk?.Number);
        if (disk is null) return;
        var list = new List<TableBackup>();
        if (Directory.Exists(_backupRoot))
            foreach (var folder in Directory.GetDirectories(_backupRoot).OrderByDescending(f => f).Take(60))
                try { list.Add(TableBackups.Load(folder)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Core.RawDisk.RawOperationException or System.Text.Json.JsonException or FormatException) { }
        foreach (var b in list.Where(b => b.Style == PartitionStyle.Mbr && b.DiskSize == disk.SizeBytes
                     && (string.IsNullOrEmpty(b.Serial) || b.Serial == disk.SerialNumber)).Take(20))
            MbrBackups.Add(new MbrBackupChoice(Loc.Instance.Format("Boot.MbrFromBackup", b.Created.LocalDateTime.ToString("g")), b.Folder));
        _mbrBackup = MbrBackups[0];
        OnPropertyChanged(nameof(MbrBackup));
    }

    private async Task SetWinReAsync(bool enable)
    {
        if (!_shell.Confirm(L("Boot.EditTitle"), L(enable ? "Boot.ConfirmWinReOn" : "Boot.ConfirmWinReOff"))) return;
        Status = await _boot.SetWinReAsync(enable);
        await LoadWinReCommand.ExecuteAsync();
    }

    private async Task EditAsync(string confirmKey, object arg, Func<Task<string>> action)
    {
        if (!_shell.Confirm(L("Boot.EditTitle"), Loc.Instance.Format(confirmKey, arg))) return;
        try
        {
            var backup = await action();
            Status = Loc.Instance.Format("Boot.Edited", backup);
            await LoadBcdAsync();
        }
        catch (Exception ex) { _err(ex); }
    }

    public override string TitleKey => "Nav.BootRecovery";
    public ObservableCollection<BcdRow> BcdEntries { get; } = new();
    private string _rename = "";
    /// <summary>New description for "Rename" on a boot entry.</summary>
    public string RenameText { get => _rename; set => Set(ref _rename, value); }
    public ObservableCollection<string> EspFiles { get; } = new();
    public ObservableCollection<BackupRow> Backups { get; } = new();
    public ObservableCollection<string> RescueLog { get; } = new();
    public AsyncRelayCommand LoadBcdCommand { get; }
    public AsyncRelayCommand ExportBcdCommand { get; }
    public AsyncRelayCommand ListEspCommand { get; }
    public AsyncRelayCommand BackupEspCommand { get; }
    public RelayCommand RepairCommand { get; }
    public AsyncRelayCommand BuildIsoCommand { get; }
    public RelayCommand CancelBuildCommand { get; }
    public string? Status { get => _status; private set { Set(ref _status, value); OnPropertyChanged(nameof(HasStatus)); } }
    public bool HasStatus => !string.IsNullOrEmpty(_status);
    public bool Building { get => _building; private set => Set(ref _building, value); }
    public string FirmwareText => _inv is null ? "" : Firmware(_inv.Firmware);

    public string RescueStatus
    {
        get
        {
            var s = _rescue.Detect();
            if (!s.AdkInstalled || !s.WinPeInstalled) return L("Rescue.NeedAdk");
            if (s.RescuePayload is null) return L("Rescue.NoPayload");
            return Loc.Instance.Format("Rescue.Ready", s.KitsRoot ?? "");
        }
    }

    private static string DocumentsFolder(string sub) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Lasteast", sub);

    private async Task LoadBcdAsync()
    {
        BcdEntries.Clear();
        var all = await _boot.EnumerateBcdAsync();
        var manager = all.FirstOrDefault(e => e.Identifier == "{bootmgr}" || e.Get("displayorder") is not null);
        var order = (manager?.Get("displayorder") ?? "").Split(new[] { ' ', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries).ToList();
        string? def = manager?.Get("default");
        foreach (var e in all)
        {
            var id = e.Identifier;
            int idx = order.IndexOf(id);
            bool boot = idx >= 0;
            RelayCommand? Move(int delta) => !boot ? null : new RelayCommand(async () =>
            {
                int j = idx + delta;
                if (j < 0 || j >= order.Count) return;
                var o = order.ToList();
                (o[idx], o[j]) = (o[j], o[idx]);
                await EditAsync("Boot.ConfirmOrder", e.Description, () => _boot.SetDisplayOrderAsync(o));
            });
            BcdEntries.Add(new BcdRow(e.Type, e.Description, id, e.Get("device") ?? "", e.Get("path") ?? "",
                boot && id != def ? new RelayCommand(async () => await EditAsync("Boot.ConfirmDefault", e.Description, () => _boot.SetDefaultAsync(id))) : null,
                Move(-1), Move(+1),
                boot ? new RelayCommand(async () =>
                {
                    if (string.IsNullOrWhiteSpace(_rename)) { Status = L("Boot.TypeName"); return; }
                    var name = _rename.Trim();
                    await EditAsync("Boot.ConfirmRename", name, () => _boot.SetDescriptionAsync(id, name));
                }) : null,
                id == def, boot));
        }
        Status = Loc.Instance.Format("Boot.BcdCount", BcdEntries.Count);
    }

    // ---- rescue media options (Module 39 §1)
    public IReadOnlyList<LevelChoice> RescueLevels => Enum.GetValues<RescueLevel>().Select(l => new LevelChoice(l, L("Rescue.Level." + l), L("Rescue.Level." + l + ".Desc"))).ToList();
    private RescueLevel _level = RescueLevel.Standard;
    public LevelChoice? SelectedLevel
    {
        get => RescueLevels.FirstOrDefault(x => x.Level == _level);
        set { if (value is null || value.Level == _level) return; _level = value.Level; OnPropertyChanged(); OnPropertyChanged(nameof(IsCustom)); }
    }
    public bool IsCustom => _level == RescueLevel.Custom;
    public ObservableCollection<ComponentChoice> CustomComponents { get; } = new();
    private RescueMediaOptions Options => new(_level, _level == RescueLevel.Custom ? CustomComponents.Where(c => c.IsSelected).Select(c => c.Name).ToList() : null);

    public ObservableCollection<DiskChoice> UsbDisks { get; } = new();
    private DiskChoice? _usb;
    public DiskChoice? UsbDisk { get => _usb; set { if (Set(ref _usb, value)) OnPropertyChanged(nameof(UsbInfo)); } }
    public bool HasUsbDisks => UsbDisks.Count > 0;
    public AsyncRelayCommand CreateUsbCommand { get; }

    /// <summary>Capacity and boot compatibility of the chosen USB disk.</summary>
    public string UsbInfo
    {
        get
        {
            var d = _inv?.Disks.FirstOrDefault(x => x.Number == _usb?.Number);
            if (d is null) return "";
            var part = WriteRescueMediaOp.PartitionSize(d.SizeBytes);
            var text = Loc.Instance.Format("RescueUsb.Info", Size(d.SizeBytes), Size(part));
            if (d.SizeBytes - part > 64UL << 20) text += " " + Loc.Instance.Format("RescueUsb.InfoRest", Size(d.SizeBytes - part));
            if (d.Partitions.Count > 0) text += " " + Loc.Instance.Format("RescueUsb.InfoErase", d.Partitions.Count);
            return text;
        }
    }

    private static string MediaCache => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lasteast", "RescueMedia");

    /// <summary>Builds the media files, then queues writing them to the USB disk (applied from Pending, like every change).</summary>
    private async Task CreateUsbAsync()
    {
        var d = _inv?.Disks.FirstOrDefault(x => x.Number == _usb?.Number);
        if (d is null) { Status = L("RescueUsb.PickDisk"); return; }
        if (!_shell.Confirm(L("Rescue.Title"), Loc.Instance.Format("RescueUsb.Confirm", d.Number, d.Model ?? "", Size(d.SizeBytes)))) return;
        var probe = new WriteRescueMediaOp(d.Number, MediaCache);
        var pre = _queue.Preview(probe);
        if (pre.Any(i => i.IsError)) { Status = string.Join(" ", pre.Where(i => i.IsError).Select(OperationText.Issue)); return; }
        Building = true;
        RescueLog.Clear();
        _cts = new CancellationTokenSource();
        var log = new Progress<string>(l => { RescueLog.Add(l); while (RescueLog.Count > 400) RescueLog.RemoveAt(0); });
        try
        {
            var folder = await _rescue.BuildMediaFolderAsync(MediaCache, Options, log, _cts.Token);
            var r = _queue.TryAdd(new WriteRescueMediaOp(d.Number, folder));
            if (r.Any(i => i.IsError)) Status = string.Join(" ", r.Where(i => i.IsError).Select(OperationText.Issue));
            else { Status = L("RescueUsb.Queued"); _openPending(); }
        }
        catch (OperationCanceledException) { Status = L("LostP.Cancelled"); }
        Building = false;
    }

    private async Task BuildIsoAsync()
    {
        var folder = _shell.PickFolder();
        if (folder is null) return;
        Building = true;
        RescueLog.Clear();
        _cts = new CancellationTokenSource();
        var iso = Path.Combine(folder, "LasteastRescue.iso");
        var log = new Progress<string>(l => { RescueLog.Add(l); while (RescueLog.Count > 400) RescueLog.RemoveAt(0); });
        try
        {
            var path = await _rescue.BuildIsoAsync(iso, Options, log, _cts.Token);
            Status = Loc.Instance.Format("Rescue.Built", path);
            _shell.RevealFile(path);
        }
        catch (OperationCanceledException) { Status = L("LostP.Cancelled"); }
        Building = false;
    }

    // ---- Lasteast Rescue on this PC (no USB)

    /// <summary>Set by the app; null in sample mode.</summary>
    public IRescueOnDiskInstaller? RescuePc { get; set; }
    public Core.Info.ISystemInfoProvider? SystemInfo { get; set; }
    public AsyncRelayCommand InstallRescuePcCommand { get; }
    public AsyncRelayCommand RemoveRescuePcCommand { get; }
    public AsyncRelayCommand RestartRescuePcCommand { get; }

    /// <summary>A volume that could hold the rescue image, with the reasons it can't (if any).</summary>
    public sealed record VolumeChoice(char Letter, string Text, bool Usable);

    public ObservableCollection<VolumeChoice> RescuePcVolumes { get; } = new();
    private VolumeChoice? _rescuePcVolume;
    public VolumeChoice? RescuePcVolume { get => _rescuePcVolume; set => Set(ref _rescuePcVolume, value); }
    public IReadOnlyList<int> RescuePcSecondsChoices => RescueOnDisk.MenuSeconds;
    private int _rescuePcSeconds = RescueOnDisk.DefaultMenuSeconds;
    public int RescuePcSeconds { get => _rescuePcSeconds; set => Set(ref _rescuePcSeconds, value); }
    private RescuePcStatus? _rescuePcState;
    public bool RescuePcInstalled => _rescuePcState?.Installed == true;
    public bool RescuePcAvailable => RescuePc is not null && _inv is { IsSampleData: false, IsElevated: true };
    public bool HasRescuePcVolume => RescuePcVolumes.Any(v => v.Usable);

    public string RescuePcStatusText
    {
        get
        {
            if (!RescuePcAvailable) return L("RescuePc.Unavailable");
            if (_rescuePcState is null) return "";
            if (!_rescuePcState.Installed) return L("RescuePc.NotInstalled") + (HasRescuePcVolume ? "" : " " + L("RescuePc.NoVolume"));
            var e = _rescuePcState.Entries[0];
            return e.Volume is { } v && _rescuePcState.State is { } st
                ? Loc.Instance.Format("RescuePc.InstalledOn", v, st.Installed.LocalDateTime.ToString("g"))
                : L("RescuePc.InstalledUnknown");
        }
    }

    /// <summary>The image is about this big at the Full level; the installer checks the real size again.</summary>
    private const ulong ImageEstimate = 700UL << 20;
    private IReadOnlyList<Core.Info.BitLockerVolume>? _bitLocker;

    private async Task LoadRescuePcAsync()
    {
        if (!RescuePcAvailable) { NotifyRescuePc(); return; }
        try
        {
            if (SystemInfo is not null) _bitLocker ??= await SystemInfo.BitLockerAsync();
        }
        catch (Exception) { _bitLocker = null; }
        var keep = _rescuePcVolume?.Letter;
        RescuePcVolumes.Clear();
        foreach (var d in _inv!.Disks)
            foreach (var p in d.Partitions.Where(p => p.Volume?.DriveLetter is not null).OrderBy(p => p.Volume!.DriveLetter))
            {
                var v = p.Volume!;
                var bl = _bitLocker?.FirstOrDefault(b => b.DriveLetter == v.DriveLetter);
                var problems = RescueOnDisk.Problems(d, p, bl, ImageEstimate);
                var text = $"{v.DriveLetter}:  {v.Label}  ·  {Loc.Instance.Format("RescuePc.Free", Size(v.FreeBytes))}  ·  {L("Common.Disk")} {d.Number}";
                if (problems.Count > 0) text += "  —  " + string.Join(", ", problems.Select(L));
                RescuePcVolumes.Add(new VolumeChoice(v.DriveLetter!.Value, text, problems.Count == 0));
            }
        var sys = char.ToUpperInvariant(Environment.SystemDirectory.FirstOrDefault('C'));
        RescuePcVolume = RescuePcVolumes.FirstOrDefault(v => v.Letter == keep && v.Usable)
                         ?? RescuePcVolumes.FirstOrDefault(v => v.Letter == sys && v.Usable)
                         ?? RescuePcVolumes.FirstOrDefault(v => v.Usable);
        try { _rescuePcState = await RescuePc!.StatusAsync(); }
        catch (Exception ex) { _rescuePcState = null; Status = ex is OperationFailedException o ? Loc.Instance.Format(o.Key, o.Detail ?? "") : ex.Message; }
        NotifyRescuePc();
    }

    private void NotifyRescuePc()
    {
        OnPropertyChanged(nameof(RescuePcAvailable));
        OnPropertyChanged(nameof(RescuePcInstalled));
        OnPropertyChanged(nameof(HasRescuePcVolume));
        OnPropertyChanged(nameof(RescuePcStatusText));
    }

    private async Task InstallRescuePcAsync()
    {
        if (!RescuePcAvailable) { Status = L("RescuePc.Unavailable"); return; }
        var v = _rescuePcVolume;
        if (v is null || !v.Usable) { Status = L("RescuePc.NoVolume"); return; }
        if (!_shell.Confirm(L("RescuePc.Title"), Loc.Instance.Format("RescuePc.Confirm", v.Letter, _rescuePcSeconds))) return;
        Building = true;
        RescueLog.Clear();
        _cts = new CancellationTokenSource();
        var log = new Progress<string>(l => { RescueLog.Add(l); while (RescueLog.Count > 400) RescueLog.RemoveAt(0); });
        try
        {
            var folder = await _rescue.BuildMediaFolderAsync(MediaCache, Options, log, _cts.Token);
            await RescuePc!.InstallAsync(v.Letter, folder, _inv!.Firmware, _rescuePcSeconds, _level.ToString(), log, _cts.Token);
            Status = L("RescuePc.Done");
        }
        catch (OperationCanceledException) { Status = L("LostP.Cancelled"); }
        Building = false;
        await LoadRescuePcAsync();
    }

    private async Task RemoveRescuePcAsync()
    {
        if (RescuePc is null || !RescuePcInstalled) return;
        if (!_shell.Confirm(L("RescuePc.Title"), L("RescuePc.ConfirmRemove"))) return;
        Building = true;
        RescueLog.Clear();
        var log = new Progress<string>(l => RescueLog.Add(l));
        var n = await RescuePc.RemoveAsync(log);
        Status = Loc.Instance.Format("RescuePc.Removed", n);
        Building = false;
        await LoadRescuePcAsync();
    }

    private async Task RestartRescuePcAsync()
    {
        if (RescuePc is null || _rescuePcState is not { Installed: true } st) return;
        if (!_shell.Confirm(L("RescuePc.Title"), L("RescuePc.ConfirmRestart"))) return;
        await RescuePc.RestartIntoAsync(st.Entries[0].Id);
    }

    public override void Refresh(AppState state)
    {
        base.Refresh(state);
        _inv = state.Inventory;
        OnPropertyChanged(nameof(FirmwareText));
        OnPropertyChanged(nameof(RescueStatus));
        var keepMbr = _mbrDisk?.Number;
        MbrDisks.Clear();
        foreach (var d in _inv?.Disks.Where(d => d.Style == PartitionStyle.Mbr) ?? Enumerable.Empty<DiskInfo>())
            MbrDisks.Add(new DiskChoice(d.Number, $"{L("Common.Disk")} {d.Number} — {d.Model} · {Size(d.SizeBytes)}"));
        _mbrDisk = MbrDisks.FirstOrDefault(x => x.Number == keepMbr);
        OnPropertyChanged(nameof(MbrDisk));
        var keepUsb = _usb?.Number;
        UsbDisks.Clear();
        foreach (var d in _inv?.Disks.Where(d => (d.Bus == BusKind.Usb || d.IsRemovable) && !d.IsWindowsDisk && !d.IsBootDisk) ?? Enumerable.Empty<DiskInfo>())
            UsbDisks.Add(new DiskChoice(d.Number, $"{L("Common.Disk")} {d.Number} — {d.Model} · {Size(d.SizeBytes)}"));
        _usb = UsbDisks.FirstOrDefault(x => x.Number == keepUsb) ?? UsbDisks.FirstOrDefault();
        OnPropertyChanged(nameof(UsbDisk));
        OnPropertyChanged(nameof(UsbInfo));
        OnPropertyChanged(nameof(HasUsbDisks));
        _ = LoadRescuePcAsync();
        OnPropertyChanged(nameof(RescueLevels));
        OnPropertyChanged(nameof(SelectedLevel));
        Backups.Clear();
        if (_inv is null || _inv.IsSampleData || !Directory.Exists(_backupRoot)) return;
        foreach (var folder in Directory.GetDirectories(_backupRoot).OrderByDescending(f => f).Take(30))
        {
            TableBackup b;
            try { b = TableBackups.Load(folder); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Core.RawDisk.RawOperationException or System.Text.Json.JsonException or FormatException) { continue; }
            var disk = _inv.Disks.FirstOrDefault(d => d.SizeBytes == b.DiskSize && (b.Serial is null or "" || b.Serial == d.SerialNumber) && (b.Model is null or "" || b.Model == d.Model));
            if (disk is null) continue;
            var op = new RestoreTableOp(disk.Number, folder, b.DiskSize, b.Serial, b.Model, b.Style, b.Partitions, b.Created);
            Backups.Add(new BackupRow($"{L("Common.Disk")} {disk.Number} — {disk.Model} · {b.Created.LocalDateTime:g}",
                Loc.Instance.Format("Boot.BackupDetail", b.Style, b.Partitions.Count, Path.GetFileName(folder)),
                new RelayCommand(() =>
                {
                    var r = _queue.TryAdd(op);
                    if (r.Any(i => i.IsError)) Status = string.Join(" ", r.Where(i => i.IsError).Select(OperationText.Issue)); else _openPending();
                })));
        }
    }
}

public sealed record LevelChoice(RescueLevel Level, string Text, string Description)
{
    public override string ToString() => Text;
}

public sealed class ComponentChoice : ObservableObject
{
    private bool _isSelected;
    public ComponentChoice(string name) => Name = name;
    public string Name { get; }
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
}

public sealed record AccountScenario(string TitleKey, string StepsKey, string? Link)
{
    public string Title => L(TitleKey);
    public string Steps => L(StepsKey);
}

public sealed class InstallationRow
{
    public InstallationRow(WindowsInstallation w)
    {
        Model = w;
        var ver = string.Join(", ", new[] { w.DisplayVersion, w.Build is null ? null : "build " + w.Build }.Where(x => !string.IsNullOrEmpty(x)));
        Title = $"{(w.ProductName.Length > 0 && w.Family is not WindowsFamily.Eleven ? w.ProductName : w.FamilyName + (w.Edition is { } e ? " " + e : ""))}"
                + (ver.Length > 0 ? $" ({ver})" : "") + $" — {w.Root}";
        Location = Loc.Instance.Format("Win.Location", w.DiskNumber?.ToString() ?? "?", w.PartitionNumber?.ToString() ?? "?", w.BootMode.Length > 0 ? w.BootMode : "—",
                       w.ComputerName ?? "—") + (w.IsRunning ? " · " + L("Win.Running") : "") + (w.JoinedDomain is { } d ? " · " + Loc.Instance.Format("Win.Domain", d) : "");
        State = w.State switch
        {
            InstallState.Ok => L("Win.State.Ok"),
            InstallState.Unsupported => L("Win.State.Unsupported"),
            _ => L("Win.State.Damaged") + ": " + string.Join("; ", w.Problems.Select(L)),
        };
    }

    public WindowsInstallation Model { get; }
    public string Title { get; }
    public string Location { get; }
    public string State { get; }
    public bool IsDamaged => Model.State != InstallState.Ok;
    public bool Encrypted => Model.Encrypted;
    public override string ToString() => Title;
}

public sealed class ProfileRow
{
    public ProfileRow(WindowsProfile p)
    {
        Model = p;
        Title = p.UserName + " — " + L("Acc.Kind." + p.Kind) + (p.MicrosoftAccountHint is { } h ? $" ({h})" : "");
    }
    public WindowsProfile Model { get; }
    public string Title { get; }
    public override string ToString() => Title;
}

public sealed class MethodRow
{
    public MethodRow(RecoveryMethod m) => Model = m;
    public RecoveryMethod Model { get; }
    public string Title => L(Model.TitleKey);
    public string Steps => L(Model.StepsKey);
    public string Impact => L(Model.ImpactKey);
    public string? Link => Model.Link;
    public bool NeedsBackupFirst => Model.NeedsBackupFirst;
}

public sealed record CompatRow(string Name, string Assistance);

/// <summary>
/// Module 39 — Windows account recovery, guidance only: every path is a supported Microsoft method. Lasteast never
/// bypasses Microsoft-account or domain authentication, never circumvents BitLocker and never reads credentials.
/// The wizard: detect installations → pick one → pick the account (local / Microsoft / work / domain) → supported
/// methods with their impact → back up first where the method can lose data → verify Windows afterwards.
/// </summary>
public sealed class AccountRecoveryPageViewModel : PageViewModel
{
    private readonly Action _openBackup;
    private readonly IShellService _shell;
    private StorageInventory? _inv;
    private InstallationRow? _installation;
    private ProfileRow? _profile;
    private string? _detectStatus;

    public AccountRecoveryPageViewModel(IShellService shell, Action openBackup)
    {
        _shell = shell;
        _openBackup = openBackup;
        OpenBackupCommand = new RelayCommand(() => _openBackup());
        CopyLinkCommand = new RelayCommand(o => { if (o is string s) { _shell.CopyToClipboard(s); Copied = Loc.Instance.Format("Acc.Copied", s); } });
        DetectCommand = new AsyncRelayCommand(DetectAsync, ex => DetectStatus = ErrorText(ex));
    }

    public override string TitleKey => "Nav.AccountRecovery";
    public RelayCommand OpenBackupCommand { get; }
    public RelayCommand CopyLinkCommand { get; }
    public AsyncRelayCommand DetectCommand { get; }
    private string? _copied;
    public string? Copied { get => _copied; private set { Set(ref _copied, value); OnPropertyChanged(nameof(HasCopied)); } }
    public bool HasCopied => _copied is not null;

    /// <summary>Set by the host: installation scanner (Windows) and BitLocker status.</summary>
    public IWindowsInstallationScanner? Scanner { get; set; }
    public Core.Info.ISystemInfoProvider? SystemInfo { get; set; }
    public bool CanDetect => Scanner is not null;

    public string? DetectStatus { get => _detectStatus; private set { Set(ref _detectStatus, value); OnPropertyChanged(nameof(HasDetectStatus)); } }
    public bool HasDetectStatus => !string.IsNullOrEmpty(_detectStatus);
    public ObservableCollection<InstallationRow> Installations { get; } = new();
    public ObservableCollection<ProfileRow> Profiles { get; } = new();
    public ObservableCollection<MethodRow> Methods { get; } = new();
    public bool HasInstallations => Installations.Count > 0;
    public bool HasProfiles => Profiles.Count > 0;
    public bool ShowEncryptionWarning => _installation?.Encrypted == true;

    public InstallationRow? SelectedInstallation
    {
        get => _installation;
        set
        {
            if (!Set(ref _installation, value)) return;
            Profiles.Clear();
            foreach (var p in value?.Model.Profiles ?? Array.Empty<WindowsProfile>()) Profiles.Add(new ProfileRow(p));
            OnPropertyChanged(nameof(HasProfiles));
            OnPropertyChanged(nameof(ShowEncryptionWarning));
            SelectedProfile = Profiles.Count == 1 ? Profiles[0] : null;
            RebuildMethods();
        }
    }

    public ProfileRow? SelectedProfile
    {
        get => _profile;
        set { if (Set(ref _profile, value)) RebuildMethods(); }
    }

    private void RebuildMethods()
    {
        Methods.Clear();
        if (_installation is null) return;
        foreach (var m in AccountRecovery.MethodsFor(_installation.Model.Family, _profile?.Model.Kind ?? AccountKind.Unknown, _installation.Model.Encrypted))
            Methods.Add(new MethodRow(m));
    }

    private async Task DetectAsync()
    {
        if (Scanner is null || _inv is null) return;
        DetectStatus = L("Win.Detecting");
        var bitlocker = SystemInfo is null ? Array.Empty<Core.Info.BitLockerVolume>() : await SystemInfo.BitLockerAsync();
        bool Encrypted(VolumeInfo v) => bitlocker.Any(b => b.Protection == Core.Info.BitLockerProtection.On
            && (string.Equals(b.VolumeGuidPath.TrimEnd('\\'), v.VolumeGuidPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) || b.DriveLetter == v.DriveLetter && v.DriveLetter is not null));
        var inv = _inv;
        var found = await Task.Run(() => Scanner.Scan(inv, Encrypted));
        Installations.Clear();
        foreach (var w in found) Installations.Add(new InstallationRow(w));
        OnPropertyChanged(nameof(HasInstallations));
        DetectStatus = found.Count == 0 ? L("Win.NoneFound") : Loc.Instance.Format("Win.Found", found.Count);
        SelectedInstallation = Installations.FirstOrDefault(i => !i.Model.IsRunning) ?? Installations.FirstOrDefault();
    }

    public IReadOnlyList<CompatRow> Compatibility => AccountRecovery.Compatibility.Select(c => new CompatRow(c.Name, L(c.AssistanceKey))).ToList();

    /// <summary>Fallback when no installation is detected: the scenarios by account type.</summary>
    public IReadOnlyList<AccountScenario> Scenarios { get; } = new[]
    {
        new AccountScenario("Acc.Msa.Title", "Acc.Msa.Steps", "https://account.live.com/password/reset"),
        new AccountScenario("Acc.Local.Title", "Acc.Local.Steps", null),
        new AccountScenario("Acc.Work.Title", "Acc.Work.Steps", "https://aka.ms/sspr"),
        new AccountScenario("Acc.Pin.Title", "Acc.Pin.Steps", null),
        new AccountScenario("Acc.BitLocker.Title", "Acc.BitLocker.Steps", "https://aka.ms/myrecoverykey"),
        new AccountScenario("Acc.Reset.Title", "Acc.Reset.Steps", null),
    };

    public override void Refresh(AppState state)
    {
        base.Refresh(state);
        _inv = state.Inventory;
        OnPropertyChanged(nameof(Scenarios)); // re-read localized text
        OnPropertyChanged(nameof(Compatibility));
        OnPropertyChanged(nameof(CanDetect));
    }
}

public sealed class BackupSourceViewModel : ObservableObject
{
    private bool _isSelected;
    public BackupSourceViewModel(string path, bool selected) { Path = path; _isSelected = selected; }
    public string Path { get; }
    public bool Exists => Directory.Exists(Path);
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
}

/// <summary>Data backup wizard: copy personal folders to another disk and verify, before repairs or resets.</summary>
public sealed class BackupPageViewModel : PageViewModel
{
    private readonly IShellService _shell;
    private StorageInventory? _inv;
    private string? _destination;
    private bool _verify = true;
    private string? _status;
    private bool _busy;
    private CancellationTokenSource? _cts;

    public BackupPageViewModel(IShellService shell)
    {
        _shell = shell;
        foreach (var f in new[] { Environment.SpecialFolder.Desktop, Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.MyPictures,
                     Environment.SpecialFolder.MyVideos, Environment.SpecialFolder.MyMusic })
        {
            var p = Environment.GetFolderPath(f);
            if (p.Length > 0) Sources.Add(new BackupSourceViewModel(p, true));
        }
        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        if (Directory.Exists(downloads)) Sources.Add(new BackupSourceViewModel(downloads, false));
        AddFolderCommand = new RelayCommand(() => { if (_shell.PickFolder() is { } f && Sources.All(s => s.Path != f)) Sources.Add(new BackupSourceViewModel(f, true)); });
        DestinationCommand = new RelayCommand(() => { if (_shell.PickFolder() is { } f) Destination = f; });
        RunCommand = new AsyncRelayCommand(RunAsync, ex => { Status = ErrorText(ex); Busy = false; });
        CancelCommand = new RelayCommand(() => _cts?.Cancel());
    }

    public override string TitleKey => "Nav.Backup";
    public ObservableCollection<BackupSourceViewModel> Sources { get; } = new();
    public RelayCommand AddFolderCommand { get; }
    public RelayCommand DestinationCommand { get; }
    public AsyncRelayCommand RunCommand { get; }
    public RelayCommand CancelCommand { get; }
    public string? Destination { get => _destination; set { if (Set(ref _destination, value)) OnPropertyChanged(nameof(DestinationText)); } }
    public string DestinationText => _destination ?? L("Backup.NoDestination");
    public bool Verify { get => _verify; set => Set(ref _verify, value); }
    public string? Status { get => _status; private set { Set(ref _status, value); OnPropertyChanged(nameof(HasStatus)); } }
    public bool HasStatus => !string.IsNullOrEmpty(_status);
    public bool Busy { get => _busy; private set => Set(ref _busy, value); }

    private async Task RunAsync()
    {
        var sources = Sources.Where(s => s.IsSelected && s.Exists).Select(s => s.Path).ToList();
        if (sources.Count == 0) { Status = L("Rec.NothingSelected"); return; }
        if (_destination is null) { Status = L("Backup.NoDestination"); return; }
        if (_inv is not null)
        {
            var destDisk = Core.Recovery.VolumeLocator.DiskOfPath(_inv, _destination);
            if (destDisk is not null && sources.Any(s => Core.Recovery.VolumeLocator.DiskOfPath(_inv, s) == destDisk))
            {
                Status = L("Backup.SameDisk");
                return;
            }
        }
        Busy = true;
        _cts = new CancellationTokenSource();
        var target = Path.Combine(_destination, $"Lasteast Backup {DateTime.Now:yyyy-MM-dd HHmm}");
        var progress = new Progress<BackupProgress>(p => Status = Loc.Instance.Format("Backup.Progress", p.Files, Size((ulong)p.Bytes)));
        try
        {
            var r = await Task.Run(() => FolderBackup.Run(sources, target, _verify, progress, _cts.Token));
            Status = Loc.Instance.Format("Backup.Done", r.Copied, Size((ulong)r.Bytes), r.Skipped, r.Failed)
                     + (r.Errors.Count > 0 ? "\n" + string.Join("\n", r.Errors.Take(5).Select(e => $"{e.Path}: {e.Error}")) : "");
            _shell.OpenFolder(target);
        }
        catch (OperationCanceledException) { Status = L("LostP.Cancelled"); }
        catch (IOException ex) when (ex.Message.StartsWith("Backup.Error.Inside")) { Status = L("Backup.Error.Inside"); }
        Busy = false;
    }

    public override void Refresh(AppState state)
    {
        base.Refresh(state);
        _inv = state.Inventory;
    }
}
