# PortPilot

[English](README.md) | 繁體中文

## 致謝

本專案的靈感來源來自 haimgel 的開源專案 [display-switch](https://github.com/haimgel/display-switch)。

本專案為非官方實作，與原作者/原專案無關。

因為我不習慣終端機介面，想要一個 GUI 版本，所以才決定動手做。
推薦大家到 haimgel 的專案頁面看看原作。

另外也感謝 [Avalonia UI](https://github.com/AvaloniaUI/Avalonia)。
我使用了他們的開源專案以及社群授權版的 VS 擴充套件來完成 GUI 的部分。

## 簡介

PortPilot 是一個以 .NET 10 + Avalonia UI 實作的跨平台螢幕訊號切換工具。
透過監聽 USB 裝置連線/斷線事件作為觸發，透過 DDC/CI 協定自動切換螢幕的輸入訊號源 (VCP 0x60)。

典型應用場景：搭配 USB Switch / KVM，在切換不同電腦時自動讓螢幕訊號跟著切換到對應的輸入源。

![PortPilot Screenshot](docs/images/Portpilot_fullscreen.png)

## 功能

- 監聽 USB 裝置插入/移除事件 (依據 VID/PID 判斷)
- 雙向觸發動作：
  - 裝置 Connected (Added) 時切換至輸入源 A
  - 裝置 Disconnected (Removed) 時切換至輸入源 B
- 偵測支援 DDC/CI 的螢幕
- Input Source 提供常見預設值
- USB 目標過濾 (Safe list)：僅監聽特定 VID/PID 的裝置
- 多國語言 (I18N)：支援系統預設 / English / 繁體中文（變更後需重啟套用）
- 系統匣 (System Tray) 常駐：
  - 關閉視窗（X）預設不會結束程式，會縮小到系統匣
  - 可透過系統匣右鍵選單快速調整「監控中 / 未監控」
- Debug mode 開關：
  - 開啟時保留最近 200 行日誌，包含已處理的 USB 事件
  - Debug log 可儲存至檔案 (debug-log.txt)

### 監控服務的運作方式

啟用監控時，PortPilot 會在背景掃描已連接的 USB 裝置。掃描只會更新裝置清單，不會觸發規則。
若掃描失敗，PortPilot 仍會嘗試監聽新事件。若監聽無法啟動，開關會回復為關閉，狀態列會顯示錯誤。

短時間出現大量事件時，每個裝置會分別保留最後一次待處理的插入與拔除事件，讓只設定單一方向的規則仍可執行。
佇列最多容納 128 筆待處理事件，額滿時會捨棄最舊的一筆。關閉監控會清空待處理事件。

## 平台支援 / 需求

### Windows
- 使用 dxva2.dll 進行 DDC/CI 通訊
- 使用 WMI 監聽 USB 事件
- 需確認螢幕支援 DDC/CI 並在螢幕 OSD 設定中開啟

### Linux
- 使用 ddcutil 進行 DDC/CI 通訊
- 使用 udevadm 監聽 USB 事件
- 系統需求：需安裝 ddcutil 並設定權限（詳見下方 Linux 設定指南）

#### Linux 系統匣相容性說明
- KDE Plasma：原生支援 (StatusNotifierItem)
- GNOME：通常需要安裝 AppIndicator / KStatusNotifierItem 類型的 Shell Extension 才能顯示系統匣圖示
- Wayland：依桌面環境與 DBus 支援狀況而定

> 維持跨平台單一路徑的系統匣實作；在部分環境下系統匣圖示可能會出現空白佔位，但右鍵選單與功能仍可正常運作。

## 系統匣 (System Tray)

- Tooltip：顯示「PortPilot is running / PortPilot 正在執行」（依語言而定）

### 左鍵點擊
- 若主視窗為隱藏狀態：顯示主視窗並還原 (Normal state)
- 若主視窗已顯示：將視窗帶至最上層 (Activate)

### 右鍵選單
- Open PortPilot / 開啟 PortPilot
- Monitoring Active / 監控中、Monitoring Inactive / 未監控
  - 與主視窗的「啟用監控服務」嚴格同步
- Exit / 離開
  - 會先儲存設定，然後完全結束程序（不受「關閉視窗縮到系統匣」影響）

## Linux 設定指南 (免 Sudo)

在 Linux 系統中，控制顯示器（透過 DDC/CI 協定）需要讀寫 /dev/i2c-* 裝置。為了安全性，這些裝置預設僅限 Root 存取。本指南將引導你完成環境設定，讓 PortPilot 軟體能在一般使用者權限下執行。

### 1. 安裝必要套件

在 Fedora / RHEL 系統上，請執行：

```bash
sudo dnf install ddcutil i2c-tools
```

在 Debian / Ubuntu 系統上：

```bash
sudo apt install ddcutil i2c-tools
```

### 2. 載入 I2C 核心模組

DDC/CI 通訊依賴 i2c-dev 核心模組。

立即載入：

```bash
sudo modprobe i2c-dev
```

設定開機自動載入：

```bash
echo "i2c-dev" | sudo tee /etc/modules-load.d/i2c.conf
```

### 3. 設定使用者群組與權限

Fedora 等發行版預設可能不會建立 i2c 群組，我們需要手動建立並將目前使用者加入。

建立群組並加入使用者：

```bash
sudo groupadd --system i2c
sudo usermod -aG i2c $USER
```

### 4. 設定 udev 規則 (關鍵步驟)

建立一個自定義規則，讓系統在發現 I2C 裝置時，自動將權限分配給 i2c 群組。

建立規則檔案：

```bash
sudo nano /etc/udev/rules.d/45-ddcutil-i2c.rules
```

在檔案中貼入以下內容：

```
KERNEL=="i2c-[0-9]*", GROUP="i2c", MODE="0660"
```

套用規則：

```bash
sudo udevadm control --reload-rules
sudo udevadm trigger
```

### 5. 套用變更與驗證

重要：重新登入

使用者群組的變更（usermod）需要登出並重新登入（或重啟電腦）後才會生效。

驗證步驟：

1. 檢查群組：輸入 groups，確認清單中包含 i2c。
2. 無 Sudo 測試：執行以下指令，若能看到螢幕資訊且無權限錯誤即成功。

```bash
ddcutil detect
```

## 使用方式

1. 勾選「啟用監控服務」，在「目標螢幕」選擇要控制的螢幕。
2. 在「觸發裝置 (USB)」選擇 USB 切換器或集線器。若找不到裝置，可勾選「顯示所有 USB 事件」。
3. 在「定義動作」設定「插入」和「拔除」時要切換的輸入源。若只想在其中一種事件發生時切換，另一項可選「無動作」。
4. 按「+ 新增規則」即會自動儲存。若已有相同 USB VID/PID 的規則，PortPilot 會更新該規則。

## 設定檔

設定檔為 JSON 格式，程式會自動儲存。

```jsonc
{
  "language": "auto",
  "rules": [
    {
      "vid": "0BDA",
      "pid": "0411",
      "onAdded": {
        "monitorId": "10001:0", // Windows format
        "inputSource": 15
      },
      "onRemoved": {
        "monitorId": "10001:0",
        "inputSource": 16
      }
    }
  ],
  "lastSelectedMonitorId": "10001:0",
  "lastInputSource": 15,
  "minimizeToTrayOnClose": true,
  "monitoringEnabled": true
}
```

注意：
- Windows monitorId 格式範例："10001:0" (HMONITOR:Index)
- Linux monitorId 格式範例："1" (I2C Bus Number)
- 設定檔採用同目錄暫存檔原子替換寫入，並透過同資料夾下的 `config.json.lock` 協調並行存檔，避免寫入中斷造成設定損毀。

### 設定值說明

- language:
  - "auto"：跟隨系統語言
  - "en-US"：English
  - "zh-Hant"：繁體中文
  - 注意：語言變更後需重啟程式才會套用到 UI
- minimizeToTrayOnClose:
  - true：按下視窗關閉鈕 (X) 時縮小到系統匣
  - false：按下視窗關閉鈕 (X) 時結束程式
- monitoringEnabled:
  - 控制 USB 監聽服務是否啟用（會被主視窗與系統匣選單同步更新）

## 輸入訊號代碼參考 (VCP Code 0x60)

| 代碼 (Hex) | 意義 |
| :-- | :-- |
| 0x0F | DisplayPort 1 |
| 0x10 | DisplayPort 2 |
| 0x11 | HDMI 1 |
| 0x12 | HDMI 2 |
| 0x01 | D-Sub (VGA) |

## 多國語言 (I18N)

1. 按主視窗右下角的「設定」。
2. 在「語言」選擇「系統預設」、「English」或「繁體中文」。
3. 儲存後可立即重啟，或等下次啟動 PortPilot 時套用新語言。

## License

請參見 [README.md#License](README.md#license)。

## 開發與版本發佈

- 開發環境、專案結構與編譯方式請參閱 [開發指南](docs/DEVELOPER_GUIDE.md)。
- 更新版號、準備 AI 協助產生的 Release Notes，以及透過 Git tag 發佈版本的流程，請參閱 [版本發佈流程](docs/RELEASE_PROCESS.md)。
