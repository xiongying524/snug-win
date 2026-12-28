# Third-Party Notices

SnugWin incorporates or relies on the following third-party projects and data:

1. **zephyr4123/snug**
   - URL: https://github.com/zephyr4123/snug
   - License: MIT License
   - Copyright (c) 2026 AoyamaShou, zephyr4123
   - Usage: Product design, core state machine architecture (`PhoneDesk`, `ScreenFit`, `TouchTranslator`, `Screenshots`, `CropGeometry`, `RemoteSession`), brand dual-screen app icon (`Assets/AppIcon`), and phone model dataset (`Assets/phone-models.json`).

2. **MolotovCherry/virtual-display-rs** (`v0.3.1`)
   - URL: https://github.com/MolotovCherry/virtual-display-rs
   - License: MIT License
   - Usage: Windows IddCx indirect virtual display driver and IPC protocol (`\\.\pipe\virtualdisplaydriver`). Binary MSI/installer packages are not committed to git and are verified via SHA256 and certificate thumbprint during installation.

3. **nomi-san/parsec-vdd**
   - URL: https://github.com/nomi-san/parsec-vdd
   - License: MIT License
   - Usage: Reference for the Parsec Virtual Display Driver (`Root\Parsec\VDA`) device interface GUID, IOCTL codes, and `HKLM\SOFTWARE\Parsec\vdd` custom mode registry layout used by the optional Parsec VDD fallback backend (`ParsecVddClient` / `ParsecPhoneDisplayService`).

4. **.NET Runtime / WPF / xUnit**
   - License: MIT License / Apache-2.0
   - Copyright (c) .NET Foundation and Contributors.
