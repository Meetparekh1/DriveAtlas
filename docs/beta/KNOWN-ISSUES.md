# Known Issues — Smart Disk HUB 0.9.0-beta.1

1. **Substring search under 3 characters**: Queries shorter than 3 characters use fast prefix matching (`<3 chars = prefix only`). Use 3 or more characters for full FTS5 substring search.
2. **WebP background images**: Selecting a `.webp` background image requires the **WebP Image Extension** from the Microsoft Store on Windows.
3. **Recycle Bin restore availability**: Restore cannot recover items that were permanently deleted or emptied from the Windows Recycle Bin outside the app; those rows are marked `"not in bin"`.
4. **Unsigned beta binary**: `SmartDiskHub.exe` is currently unsigned and may trigger a Windows SmartScreen prompt on first launch.
5. **Windows 10 22H2**: Automated tests and layout captures were verified on Windows 11; Windows 10 22H2 matrix cells are pending external tester verification.
