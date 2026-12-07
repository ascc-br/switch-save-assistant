# Changelog

Notable changes to Switch Save Assistant will be recorded here after public versioning begins.

## Unreleased — 0.1.0-preview.3 candidate

### NxEmu

- Shared game metadata, logical-player bindings and Folder mappings.
- Manual bidirectional synchronization of eligible personal saves with explicit preview and confirmation.
- SHA-256 manifests, verified backups, transactional replacement, retained recovery areas and pending-transaction guards.
- Manual restore of verified NxEmu backups from completed personal-save transactions to the original destination; a new verified backup and transactional rollback protect the current save. Read-only and lab modes do not expose restore.
- Normal startup enables manual synchronization; `--nxemu-read-only` retains preview-only mode.
- Improved backup table wrapping and recovery-area warning, including cloud-storage implications.
- 15K.5 baseline: 614 tests passed on Windows and both directions validated on disposable save copies. Candidate release verification remains pending.

## Earlier development baseline

### Current development baseline

- Windows WPF desktop application using .NET 10.
- Switch/DBI-MTP ↔ local Folder workflow.
- Eden emulator ↔ local Folder workflow.
- Localized interface for Portuguese (Brazil), English and Spanish.
- Logical player profiles with provider-specific identity bindings.
- Folder alias collision detection and conservative reconciliation with safety backups.
- Developer diagnostic project and automated regression tests.
- Source cleanup ahead of the first public repository/release.
- MIT license adopted, with third-party notices and a NuGet dependency inventory.

### Planned before first public release

- Complete manual regression and security/license checks.
- Publish build instructions and continuous integration.
- Build a portable Windows x64 distribution and Windows installer.
- Publish GitHub Releases with SHA-256 checksums and release notes.

> The preview.3 candidate is not a published release.
