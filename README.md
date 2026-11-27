# Sector Atlas

## Download and run

1. Open **Releases** on the project’s GitHub page. Under **Assets**, download the ZIP ending in `-win-x64.zip`.
2. In File Explorer, right-click the ZIP and choose **Extract All**.
3. Open `DiskMap.exe` from the extracted folder. Keep `SectorIO.dll` beside it.

To verify the download, open PowerShell in the download folder and run `Get-FileHash .\SectorAtlas-v0.1.0-win-x64.zip -Algorithm SHA256` using the ZIP’s filename. Compare the hash with the first line of the release’s `.sha256` file. The remaining lines cover the extracted files, including the program and its source code.

## Access modes

- **Standard access** lets you track files your account can open, request device verification, and see overall RAM usage.
- **Administrator** also lets you read raw sectors, identify the file that owns an NTFS cluster, see confirmed free clusters, and inspect RAM pages on supported systems. To use it, right-click `DiskMap.exe` and choose **Run as administrator**.

## Demo — Find Firefox’s `xul.dll` clusters

[Watch the 30-second Firefox demo](docs/demo/sector-atlas-firefox.mp4)

1. Start `DiskMap.exe` with **Run as administrator**. Check that the sidebar says **Administrator**.
2. Click **Choose app…**, search for Firefox, and click **Track app**. Click **Map install folder…**, confirm the folder containing `xul.dll`, and click **Map folder**.
3. Select `xul.dll` in **Install-folder files**. Double-click marked tiles until each tile represents one cluster, then single-click a marked cluster.
4. Under **Files on this page**, wait for Windows to show `xul.dll` as the owner. Double-click the marked cluster to see its sectors, then click the path beside **File data at sector** to select the DLL in File Explorer.

## Contact

For issues, feature requests, or questions, email me at [dz20th@gmail.com](mailto:dz20th@gmail.com). I’m open to suggestions.

---

Copyright © 2026 Sector Atlas contributors · [GNU GPL version 3 only](LICENSE)
