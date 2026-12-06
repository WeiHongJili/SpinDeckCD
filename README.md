# TrayDeck

[![Windows](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011-0078D6?logo=windows)](https://github.com/WeiHongJili/TrayDeck)
[![.NET 9](https://img.shields.io/badge/.NET-9.0%20WPF-512BD4?logo=dotnet)](https://dotnet.microsoft.com/download/dotnet/9.0)
[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg)](LICENSE)

> **復古實體 CD 機 × 迷你浮動小工具 × 無損專輯庫（Windows 專用）**
>
> A lightweight, zero-dependency Windows Audio CD player styled after classic portable Discman / Hi-Fi hardware — featuring a spinning cover-art disc window, backlit LCD, automatic album metadata lookup, global hotkeys, system tray integration, and a built-in lossless WAV album library.

---

<!-- 截圖區：之後將實機截圖放入 docs/ 後取消註解即可顯示
<p align="center">
  <img src="docs/player.png" width="380" alt="TrayDeck Mini Player" />
  <img src="docs/library.png" width="520" alt="TrayDeck Album Library" />
</p>
-->

## ✨ 主要特色 / Features

- **原生數位光碟播放（Native Digital Audio Extraction）**
  - 直接透過 Windows `DeviceIoControl`（`IOCTL_CDROM_READ_TOC` / `IOCTL_CDROM_RAW_READ`）數位讀取標準 Red Book 44.1kHz / 16-bit 立體聲 PCM 經 `waveOut` 輸出，完整支援內接 SATA 與外接 USB 光碟機。
  - 即時偵測放入／退出光碟（`WM_DEVICECHANGE`），支援智慧上一首（超過 3 秒重播本曲）、拖曳進度條、隨機播放、單曲／全片循環與一鍵退片。
- **復古實體機 × 迷你浮動介面（Retro Discman Mini Widget）**
  - 無邊框暖復古金屬與深色面板機身，可隨意拖曳停駐桌面角落、一鍵釘選置頂（`📌`）並記憶上次位置。
  - 播放／暫停／擷取時皆具真實加減速慣性的**旋轉光碟視窗**，抓到封面後會直接印在旋轉中的 CD 盤面上。
  - **3 種復古背光 LCD 配色**切換（`💡`），內建跑馬燈曲名、剩餘時間切換、即時立體聲分段 VU 音量表，以及滾輪微調音量。
- **自動連網抓取專輯資訊與封面（Automatic Metadata & Cover Art）**
  - 依光碟 TOC 計算標準 **MusicBrainz DiscID** 查詢專輯名稱、演出者、年份與曲目，並支援離線 **CD-TEXT** 讀取。
  - 兩階段即時更新（曲目文字立即顯示不卡頓），自動從 **Cover Art Archive** 與 **Apple iTunes** 抓取高畫質封面並本機快取；也支援手動「🖼️ 換封面」。
- **本機音樂匯入 & 拖曳播放（Local Music Playback — v1.1.0 New!）**
  - 沒有光碟機也能用！內建 Windows Media Foundation 解碼，直接支援 **MP3、FLAC、M4A / AAC、WAV、WMA** 等常見音檔格式（零外部套件依賴）。
  - 支援點擊專輯庫「**➕ 匯入音樂**」（匯入整包專輯資料夾或多選單曲），或直接**將音樂資料夾／檔案拖曳到播放器與專輯庫視窗**即匯入並旋轉播放！
  - 自動讀取 MP3 (ID3v2) / FLAC / M4A 內嵌曲名、歌手、專輯、年份與內嵌封面圖（或資料夾內的 `cover.jpg`）；不複製原檔，移除清單時也絕不刪除原始檔案。
- **專輯庫 & 無損存入本機（Album Library & Lossless WAV Ripping）**
  - 自動收錄放入過的每一張 CD，提供封面牆瀏覽、分類篩選與關鍵字搜尋。
  - 一鍵將實體 CD 以 **無損 CD 音質（44.1kHz / 16-bit WAV）** 連同封面存至 Windows `音樂\TrayDeck\`，之後免放實體光碟也能直接從專輯庫播放。
- **全域快捷鍵與系統匣常駐（Global Hotkeys & System Tray）**
  - 按 `—` 縮小至右下角系統匣常駐、按 `✕` 完整關閉程式。

---

## ⌨️ 快捷鍵 / Shortcuts

### 全域快捷鍵（縮小至系統匣依然有效）
| 快捷鍵 | 功能 |
| :--- | :--- |
| `Ctrl + Alt + Space` | 播放 / 暫停 |
| `Ctrl + Alt + ←` / `→` | 上一首 / 下一首 |
| `Ctrl + Alt + ↑` / `↓` | 音量大 / 音量小 |
| `Ctrl + Alt + E` | 退片 |
| `Ctrl + Alt + D` | 顯示 / 隱藏播放器 |

### 視窗內快捷鍵
`Space` 播放/暫停 · `←` / `→` 切歌 · `↑` / `↓` 音量 · `M` 靜音 · `S` 隨機 · `R` 循環 · `L` 展開曲目抽屜 · `K` 開啟專輯庫 · `T` 視窗置頂 · `Esc` 縮小至系統匣

---

## 📦 下載與安裝 / Download

前往 [Releases](https://github.com/WeiHongJili/TrayDeck/releases) 頁面下載最新版本：
- **`TrayDeck-vX.Y.Z-win-x64-lite.zip`**（輕量版，約 570 KB，需安裝 [.NET 9 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/9.0)）
- **`TrayDeck-vX.Y.Z-win-x64-standalone.zip`**（獨立免安裝版，無須額外安裝 .NET）

解壓縮後雙擊 `TrayDeck.exe` 即可使用，亦可釘選至 Windows 工作列。

---

## 🛠️ 從原始碼建置 / Build from Source

需求：**Windows 10 / 11** + **.NET 9 SDK**（零外部 NuGet 相依套件）。

```powershell
# 編譯並執行
dotnet run -c Release

# 打包為單一執行檔（輕量版）
dotnet publish TrayDeck.csproj -c Release -r win-x64 --no-self-contained -p:PublishSingleFile=true -p:DebugType=none -o dist
```

---

## ⚖️ 聲明與授權 / Legal Notice & License

- 本軟體的 CD 音軌擷取（存入本機 WAV）功能僅供使用者對**自身合法購買之正版實體 CD 進行個人非營利備份**使用，不含任何防盜拷破解機制，請遵守當地著作權法規，切勿散布或作商業用途。
- 本專案採用 [MIT License](LICENSE) 開源授權。
