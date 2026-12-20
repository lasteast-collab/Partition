# Implementation status

Legend: ✅ implemented · 🟡 implemented with a stated limit · ⏳ not built yet · 🚫 will not be built (see note)

> **How this is verified.** Every push is built and tested on GitHub Actions (`windows-latest`): the full solution
> including the WPF app, 179 unit tests, and 38 integration tests that run the real engine as administrator against
> freshly created VHDX virtual disks and read the results back through Windows (partition editing, conversions, move,
> clone, merge, copy, wipe, FAT32→NTFS, reformat keeping files, primary↔logical, MBR boot-code repair, boot-sector repair,
> undelete of files deleted by Windows, table restore, bcdboot onto an ESP, offline registry edit, virtual-disk tools,
> rescue-USB writing, exFAT move, background-check task registration, NVMe health, unbuffered benchmark, surface test), then builds the installer, installs it silently,
> runs the CLI and uninstalls. Nothing in CI touches a physical disk. Rows marked 🟡 say what CI cannot exercise.

## By specification module

| Module | Status | What is there · limits |
|---|---|---|
| 1 Identity (name, penguin logo, splash, about) | ✅ | Penguin emblem throughout (the provided artwork; see reconciliation below) |
| 2 Professional UI (dashboard, sidebar, maps, themes, RTL, DPI) | ✅ | Dark/Light/system, 6 accents, high-contrast themes follow Windows, window fits small screens |
| 3 Smart Fix | ✅ | Space, layout, alignment, unreadable/RAW volumes (cause-specific advice), unallocated space, MBR > 2 TB, TRIM, dynamic disks, EFI/Recovery, temp files, Recycle Bin, hibernation, disk health / temperature / wear (reported values only), dirty bit, BitLocker, fragmentation / retrim, old downloads, large files. Fixes go through the pending queue |
| 4 Partition management | ✅ | Create, delete, format, resize/extend/shrink, move, label, letter, merge (verified copy → delete → extend), split, copy partition, hide/unhide, set active, type ID, cluster size (reformat keeping files), wipe, check/repair file system, initialize, primary↔logical |
| 5 Interactive editor | ✅ | Drag a partition's right edge on the map (snaps to MiB, kept within the shrink/extend limits, live size shown); the size opens in the editor for review. Keyboard: typed size or slider |
| 6 Layout simulator | ✅ | Every change simulated before it is queued and again before it runs |
| 7 Storage analyzer | ✅ | Treemap drill-down, largest/old/recent/empty, types, duplicates (SHA-256), Recycle Bin removal with re-checks |
| 8 Smart partition assistant | ✅ | Multilingual intents → simulator-checked plans; never applies anything |
| 9 One-click C: expansion | ✅ | Adjacent space, or Recovery moved out of the way first |
| 10 Disk cloning | ✅ | Sector-by-sector or used-space, chosen partitions, new or same IDs, SHA-256 verification, VSS for the running C:, one source to several disks in sequence |
| 10 Clone to a smaller disk | ✅ | "Prepare the source to fit": one NTFS partition shrunk (used data + 2 GB kept) and the partitions after it moved; applied first, then the clone. MBR extended/logical sources are refused |
| 11 Clone compatibility check | ✅ | Same simulator as the engine |
| 12 Windows OS migration | 🟡 | Fit check, preparation (also when a data partition sits between C: and Recovery: Recovery moves in front of it, the data partition stays), replace-disk or keep-both (bcdboot + the copy's own C:). Every part runs in CI; a full migration of a running Windows has not (the runner's system disk is not ours) |
| 13 Partition & file recovery | ✅ | Lost partitions (quick/deep, backup boot sectors), NTFS/FAT32/exFAT undelete, LZNT1, damaged boot sector / MFT read through backups, carving (JPEG, PNG, GIF, PDF, Office/ZIP, MP4/MOV/HEIC), disk images, file preview, found-file list export, recovery report next to the recovered files |
| 13 Fragmented carving | 🟡 | Files split in two pieces are rebuilt for JPEG (when they use restart markers) and PNG (every chunk CRC must match across the join and to the end, so a wrong join is never reported as whole; large single-IDAT files included). Otherwise the first piece is returned and marked "only the first part". Other formats (GIF, PDF, ZIP/Office, MP4): fragmented files are skipped, never reported as complete |
| 13 EFS-encrypted files | 🚫 | Listed, not extracted: unreadable without the owner's keys |
| 14 / 39 Rescue Boot media | 🟡 | Standard / Advanced / Full / Custom Windows PE from the user's own ADK; ISO, or a USB drive (one active FAT32 partition ≤ 32,000 MiB, UEFI + legacy BIOS, Microsoft-signed so Secure Boot stays on) written through the engine and verified file by file against a SHA-256 manifest. USB writing runs in CI on a VHDX. **On this PC (no USB):** the same image stored as `\Lasteast\Rescue\boot.wim` on an internal, unencrypted NTFS volume and added to the Windows boot menu as a RAM-disk Windows PE entry (Microsoft's documented method; Windows stays the default; BCD backed up first; BitLocker suspended for one restart before boot changes; "Restart into Lasteast Rescue" uses a one-time boot and a full restart; removed by the uninstaller; the rescue menu warns when Windows was hibernated or shut down with Fast Startup). Adding and removing the entry runs in CI on a separate BCD store file and a VHDX. Building from the ADK and booting WinPE are not run in CI (no ADK on the runner) |
| 39 §2 Rescue interface | ✅ | Console menu (WinPE has no desktop UI): the 12 items of the spec plus media verification; every change through the same engine, typed APPLY plus disk-number confirmation for physical disks |
| 39 §4 Windows detection | 🟡 | XP – 11 (11 from the build number), edition, version, location, boot mode, computer name, domain, profiles, damaged installs (missing hives, kernel, boot loader), BitLocker. Reads only the SOFTWARE and SYSTEM hives (own read-only hive parser, unit-tested on generated hives); not run against real offline installations in CI |
| 39 §5–7 Account recovery | ✅ guidance only | Wizard: installation → account (local / Microsoft / work / domain from the profile list and sign-in cache — "unknown" when it cannot be read) → supported methods with their impact on files, encryption and apps → backup first → verify afterwards. Compatibility table XP – 11. Backup wizard with size estimate, space check, verification and report |
| 39 Password removal / SAM editing / credential extraction / BitLocker bypass | 🚫 | Excluded by the spec's own safety rules |
| 15 Boot repair | 🟡 | bcdboot rebuild (old BCD exported first), MBR boot code repair (from backup or bootsect), BCD default/timeout/order/rename, WinRE status and enable/disable. Rebuilding the runner's own boot store is not run in CI |
| 16 EFI partition manager | ✅ | List, check required files, back up, restore (current ESP backed up first) |
| 17 BitLocker assistant | ✅ | Status, recovery-key guidance; never unlocks, decrypts or reads keys |
| 18 Virtual disk manager | ✅ | Create, attach (also read-only), detach, expand, shrink (VHDX), compact, convert VHD↔VHDX |
| 19 Disk health monitor | 🟡 | NVMe health log, ATA SMART, Windows reliability counters, background monitoring with Windows notifications, also while the app is closed (per-user scheduled task; free space always, drive health only when allowed to read it). ATA SMART is not reachable behind most USB bridges; no SATA disk on the CI runner |
| 20 Performance lab | ✅ | Sequential 1 MiB, random 4 KiB at QD1 and QD32, latency median / 99th percentile / worst, cache bypassed, history with change against the previous run, read-only surface test |
| 21 Storage cleanup | ✅ | Temp, crash dumps, error reports, Delivery Optimization, Windows logs (30 days), old downloads (90 days, review first), Chrome/Edge/Firefox caches (refused while the browser runs), Windows Update components (DISM) |
| 22 SSD/HDD optimization | ✅ | Retrim for SSDs, defragment for HDDs only — SSDs are never defragmented |
| 23 File operations | ✅ | Verified copy/move between disks (originals to the Recycle Bin only after every copy is verified), shrink blockers with guidance |
| 24 Technician mode | ✅ | Reports (HTML, PDF, CSV, JSON; serials masked), saved workflows, multi-disk cloning |
| 25 Storage Spaces / RAID | 🟡 | Storage Spaces overview, detection of RAID controller volumes, Storage Spaces disks, dynamic disks, Linux md members and pool partitions with a warning before any change. Detection only: arrays are never built or changed |
| 26 Disk conversion | ✅ | MBR↔GPT without data loss, FAT32→NTFS, basic↔dynamic, primary↔logical. Converting the running Windows disk is left to Microsoft's MBR2GPT (needs a firmware change too) |
| 27 Secure erase | ✅ | Wipe partition/disk (zeros, random, 3 passes) with verification; device sanitize for SSDs; system disk refused; serial-number confirmation |
| 28 Operation queue | ✅ | Validated adds, undo, reorder, preview, typed APPLY, history; saved/loaded as workflows (re-simulated on load, other disks reported) |
| 29 Backup & recovery protection | ✅ | Partition table backed up and verified before every write; restore from backups |
| 30 Command line | ✅ | inventory, scan-lost, undelete, undelete-image, bootsector, backup, bcd, account-help, rescue, op (create … clone, wipe, check, convert-fs, active; dry-run unless `--apply --confirm APPLY`), report (HTML/PDF/CSV/JSON), vdisk |
| 31 AI assistant | ✅ | Optional, off by default, plans only, every step re-checked; never invents SMART data |
| 32 Languages | ✅ | EN, HE, AR, FR, ES, DE, RU — 1,420 keys each, placeholder-checked, full RTL (PDF reports too) |
| 33 Settings | ✅ | Language, theme, accent, safety (physical disks), monitoring interval and thresholds, notifications, start with Windows, log retention, report privacy, update check (off by default) |
| 34 Licensing | ✅ | Free / Pro / Technician; safety, repair and recovery never gated |
| 35 Technical requirements | ✅ | .NET 8, WPF, MVVM, Windows 10/11 x64, PerMonitorV2 |
| 36 Data safety | ✅ | See SAFETY.md |
| 37 Roadmap | — | All phases delivered; open items are the ⏳ rows above |
| 38 Testing | ✅ | Unit + VHDX integration + installer smoke test on every push |

## Accessibility

| Feature | Status | Notes |
|---|---|---|
| Keyboard access, visible focus ring on every button (also on accent buttons) | ✅ | |
| Automation names on icon-only buttons, inputs and lists | ✅ | |
| Windows high-contrast themes | ✅ | System colours applied live when high contrast is switched on or off |
| Screen-reader walkthrough on real assistive technology | ⏳ | Not possible in CI |

## Not built yet (⏳)

- Reassembling fragmented files other than two-piece JPEGs and PNGs (GIF, PDF, ZIP/Office, MP4), and files split into three or more pieces.
- Moving ReFS partitions (refused: its position records are not documented well enough to patch safely). exFAT moves are supported.
- Code signing (needs a certificate; SmartScreen may warn until then).

## Spec reconciliation

- The first spec asks for a wolf logo; the second for a penguin mascot. The provided artwork is a penguin, so the penguin is used throughout.
- Windows PE has no desktop UI framework, so the rescue environment is a console menu with the same engine and confirmations as the app.
- The rescue media is built from Microsoft's Windows ADK installed by the user; Windows PE is never redistributed.
