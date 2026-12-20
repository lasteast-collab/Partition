# Changelog

## 1.0.0-preview.5

- **Lasteast Rescue on this PC, without a USB drive** (Boot & Rescue Media): the same rescue system as the USB is
  stored on an internal NTFS volume and added to the Windows boot menu; Windows stays the default and the menu waits
  a few seconds (your choice). "Restart into Lasteast Rescue" starts it once with a full restart. The boot
  configuration is backed up before every change, BitLocker is suspended for one restart as Microsoft advises, and
  the volume must not be BitLocker-encrypted (the boot manager reads the image before anything is unlocked).
  Removing it, or uninstalling Lasteast, removes the entry and its files and puts the menu wait back.
- The rescue menu warns when Windows on a disk was hibernated or shut down with Fast Startup, because changing its
  disks from the rescue system could then lose data.
- `lasteast rescue-boot status | remove` on the command line.

## 1.0.0-preview.4

- Resize by dragging: drag a partition's right edge on the disk map; the new size opens in the editor for review.
- File recovery by content rebuilds JPEG photos split in two pieces (when they use restart markers); otherwise the
  first piece is recovered and clearly marked as partial.
- exFAT partitions can be moved (tested on Windows).
- Settings › Monitoring › "Keep checking when Lasteast is closed": a scheduled task under your own account checks
  free space at the chosen interval and shows a notification once per new problem. Removed again when switched off
  or when the app is uninstalled.
- Moving Windows to a smaller disk now also works when a data partition sits between C: and the Recovery partition:
  C: is shrunk, Recovery moves in front of the data partition, and the data partition stays where it is. It is
  only refused when that data partition starts so close behind C: that there is no room, and the message says what
  to do.
- A partition can be moved past another partition into free space on the other side (tested on Windows).
- File recovery by content also rebuilds PNG pictures split in two pieces. Every chunk's checksum must match across
  the join and up to the end, so a wrong join is never offered as complete. If the second piece is gone, the part
  that checks out is recovered and marked as partial.

## 1.0.0-preview.3

**Lasteast Rescue Boot (Module 39)**
- Create Rescue Boot USB: pick a USB flash drive or external SSD (internal disks are never offered), choose Standard,
  Advanced, Full or Custom, and the media is built from your Windows ADK and written through the pending list like any
  change — one active FAT32 partition that starts on UEFI (Secure Boot on) and legacy BIOS PCs, every file read back
  and checked against a SHA-256 manifest. The rescue menu can re-check the media at any time (V).
- The rescue menu now has the twelve sections of the spec: disk & partition manager, account recovery, boot repair,
  clone, partition recovery, file recovery, backup (size estimate, space check, report), disk health, surface scan,
  secure wipe, virtual disks, restart.
- Windows detection (XP to 11) on every drive: version, edition, boot mode, computer name, domain, user profiles and
  damaged installations. Only the SOFTWARE and SYSTEM hives are read.
- Account recovery wizard: pick the installation and the account; it tells local, Microsoft, work/school and domain
  accounts apart and shows only the supported methods, with what each one affects. Compatibility table XP – 11.

**Technician & settings**
- Saved workflows: save the pending list to a file and load it on another PC — every step is simulated again and
  disks that differ are reported before anything is added.
- Clone one master disk to several disks in sequence.
- PDF reports (all seven languages, right-to-left included).
- Settings: start with Windows, Windows notifications for monitor alerts, log retention, report privacy, and an
  optional update check against GitHub releases (off by default; nothing is downloaded automatically).

**Cleanup & files**
- Browser caches (Chrome, Edge, Firefox — refused while the browser is open), Windows logs, old downloads, and
  Windows Update component cleanup with DISM.
- Copy or move folders between disks with verification; originals go to the Recycle Bin only after every copy checks out.

**Recovery, cloning, performance**
- File preview (text, pictures, hex) straight from the scanned volume, in memory only; export of the found-file list;
  a CSV report is written next to recovered files.
- Clone to a smaller disk: "Prepare the source to fit" shrinks one NTFS partition and moves the ones after it.
- Performance Lab: queue-depth 32 random reads, latency median / 99th percentile / worst, and a history that compares
  each run with the previous one.
- RAID awareness: controller volumes, Storage Spaces, dynamic disks and Linux RAID members are marked, and changing an
  array member asks for care first.

**Accessibility**
- High-contrast themes, visible focus ring on accent buttons, names for icon-only buttons and unlabeled inputs.

**Recovery**
- File Recovery reads volumes whose start is damaged through the file system's backup boot sector — in memory only,
  nothing is written — so files can be copied off with their names before any repair. "Copy files…" on unreadable
  partitions in Partition Recovery. A damaged MFT record 0 is read from $MFTMirr.
- NTFS-compressed files (LZNT1) are now recovered, deleted ones included. Very fragmented files (attribute lists) are
  read from damaged volumes; deleted ones are reported honestly as not locatable (Windows truncates them on delete)
  instead of producing an empty file.

## 1.0.0-preview.2

**Fixes**
- The main window now fits the screen: on 1366×768 laptops (or with high display scaling) it opened larger than the
  screen with its title bar and close button out of reach. It now opens maximized on small screens and centred otherwise.
- Smart Fix gave the wrong advice for RAW drives (chkdsk cannot run on them). Advice now depends on Windows' actual
  error: RAW, damaged, BitLocker-locked, read errors; empty card readers are no longer reported.
- Raw disk access without administrator rights now says so instead of "Access is denied".
- Removed leftover "planned for Phase N" texts; those findings open the pages that exist now.

**Repair a damaged boot sector** — Partition Recovery lists partitions that are in the table but unreadable (RAW) and
checks their boot sector in seconds. When the file system's own backup is valid (NTFS: last sector, verified against
the MFT; FAT32: sectors 6–8; exFAT: checksummed backup boot region), the repair is queued like any other operation:
preview, typed confirmation, the replaced sectors saved, write, read-back, and Windows must mount the volume afterwards.
CLI: `bootsector <disk> <offset>`, `op <disk> repair-boot-sector offset=… fs=…`.


**Recovery**
- exFAT deleted-file recovery (USB sticks, SD cards, camera cards), including files in deleted folders.
- "Search by file content" (file carving) finds photos, videos, PDF and Office files after a format or on unreadable file
  systems; it is also used automatically when no file system is recognised. Names and folders cannot be recovered this way.
- Disk-image files as a recovery source: raw images and fixed VHDs are read directly, VHDX and dynamic VHDs are attached
  read-only. Whole-disk sources for searching when the partition table is gone.
- Command line: `undelete --by-content`, `undelete-image`.

**Disk management**
- Partition attributes: set active (MBR), hide / unhide, change partition type; initialize a blank disk as GPT or MBR.

## 1.0.0-preview.1

First complete preview of Lasteast Partition: all 11 roadmap phases are implemented. "Preview" because the app has been
tested extensively on virtual disks (every build runs the engine against real VHDX disks as administrator on Windows),
but not yet in the field on many physical machines. Physical disks stay locked until you allow them in Settings › Safety.

**Disk management** — disk maps, create / delete / format / resize / label / drive letter, initialize, MBR↔GPT without
data loss, move partitions (crash-resumable), clone disks or partitions (used-space or sector-by-sector, verified),
OS migration to a new disk (with boot preparation when both disks stay connected). Every change: before/after preview,
typed confirmation, partition-table backup, verification after each step.

**Recovery** — lost-partition scan (quick/deep; NTFS, FAT32, exFAT, NTFS backup boot sector) and restore; deleted-file
recovery from NTFS and FAT32 to another disk; partition-table restore from automatic backups; BCD viewer/export, ESP backup,
boot repair; Rescue Boot ISO builder (uses your own Windows ADK + WinPE); account-recovery guidance using Microsoft's
supported methods only; data backup with verification.

**Health & performance** — NVMe health log, ATA SMART, Windows reliability counters (reported values only), benchmark,
read-only surface test, background monitoring.

**Tools** — Smart Fix ("Scan my computer"), storage analyzer, cleanup, virtual disks, shrink-blocker analysis, BitLocker and
Storage Spaces overview, technician reports (HTML/CSV/JSON), assistant (optional AI planner, never executes), command line
with dry-run, portable mode, signed licenses (safety features never gated), 7 languages including Hebrew and Arabic (RTL).

Known limitations are listed honestly in docs/STATUS.md. The installer is not code-signed yet, so Windows SmartScreen may warn.
