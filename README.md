# SanmiToys

> **Next-Generation Windows Desktop Utility Suite**  
> A modular productivity suite for power users on Windows.

[![.NET 8](https://img.shields.io/badge/.NET-8.0-512BD4?logo=dotnet)](https://dotnet.microsoft.com/)
[![UI Fluent](https://img.shields.io/badge/UI-WPF--UI%20Fluent-0078D4?logo=windows)](https://wpfui.lepo.co/)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011-0078D7)]()
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](https://opensource.org/licenses/MIT)

---

## 🚀 Modules

### 🖐️ **FluidDrag**
Intuitively move windows simply by clicking and dragging empty background areas—no need to aim for the title bar.
- Automatic exclusion for full-screen apps and maximized windows
- Flexible exclusion rules by process name or window title

### 💡 **FocusDimmer**
Seamlessly dims non-active windows to eliminate distractions and maximize your focus.
- Multi-monitor support (synchronized or per-display settings)
- Modern color palette dimming & automatic idle dimming
- Built-in Window Inspector for one-click exclusion and whitelist management

### 🔍 **SnapTrans**
Snipping-tool-style area selection with instant OCR text recognition, real-time translation, and Text-to-Speech (TTS).
- Supports multiple translation engines: Google, DeepL, Gemini, and OpenAI
- Automatic clipboard copy for both source and translated text

### 🔊 **SwiftVolume**
Independent taskbar tray icon, modern flyout volume mixer, mouse wheel adjustments, and HUD overlays.
- Per-device volume mixer controls
- Mouse wheel volume scrolling with a sleek HUD display

### 🎛️ **OmniGlance**
Sleek all-in-one status desktop overlay seamlessly integrating wireless device battery monitoring, real-time machine performance (CPU / RAM), and smart clock/calendar.
- Multi-brand wireless battery tracking (Logicool Lightspeed/Unifying, Razer HyperSpeed, WebHID, Bluetooth LE, and laptop battery)
- Smooth breathing pulse notifications on low battery
- Compact capsule expanding smoothly on hover or alert with Fluent animations
- High-quality vector scaling (70%–150%) and flexible screen positioning (Top/Bottom, Center/Left/Right, or custom)

---

## 🌐 Supported Languages

SanmiToys is fully localized in:
- 🇯🇵 日本語 (Japanese)
- 🇺🇸 English
- 🇨🇳 简体中文 (Simplified Chinese)
- 🇹🇼 繁體中文 (Traditional Chinese)
- 🇰🇷 한국어 (Korean)

---

## ☕ Support the Developer

If you find SanmiToys helpful, consider supporting ongoing development and new features!

- **🇯🇵 Japan**: [Support via OFUSE](https://ofuse.me/d3a3316d)
- **🌍 Global**: [Ko-fi](https://ko-fi.com/sanmiri)

---

## 🛠️ Build & Run

```powershell
# Clone the repository
git clone [https://github.com/333mm/SanmiToys.git](https://github.com/333mm/SanmiToys.git)

# Build solution
dotnet build SanmiToys.sln

# Run Host application
dotnet run --project src/SanmiToys.Host/SanmiToys.Host.csproj
```

## 📦 Publishing an auto-update release

Push a semantic-version tag to publish the Win32 installer and Velopack update feed to GitHub Releases. The workflow automatically preserves the previous feed to generate delta updates.

To include release notes in both GitHub Releases and the update package, commit `.github/release-notes/<tag>.md` (for example, `.github/release-notes/v1.0.0-beta.224.md`) before tagging.

```powershell
git tag v1.0.0-beta.223
git push origin v1.0.0-beta.223
```

Tags containing a prerelease suffix such as `-beta.223` are published as GitHub prereleases; normal tags such as `v1.0.0` are published as stable releases.
