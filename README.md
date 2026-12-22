# 梯子小控件 (ProxyBar)

一个专为 **Windows 11** 打造的**原生任务栏内嵌代理监控小控件**（.NET 8 WPF，无 Electron 臃肿依赖，待机 CPU 几乎为 `0%`）。

它直接嵌入 Windows 11 任务栏内部，不会随窗口乱跑或误触，**自动兼容所有开启系统代理的代理客户端**（Clash Verge Rev / Mihomo / v2rayN / sing-box / Hiddify / FlClash / 各类自定义客户端等），并在检测到 Clash Verge Rev 时自动解锁原生模式切换与节点切换面板。

---

## 核心特性

- **原生嵌入 Windows 11 任务栏**：采用与任务栏原生子窗口一致的 `SetParent → Shell_TrayWnd` 嵌入方案，不抢窗口焦点、最大化不遮挡、全屏自动隐藏、Explorer 重启后自动重新贴靠。
- **全代理客户端通用**：自动读取 Windows 系统代理端口，无论使用哪款代理软件，都能实时显示连通状态、代理延迟、国内直连对比延迟、历史波动折线与实时上下行网速。
- **Clash Verge Rev 原生增强**：自动识别新版 Clash Verge Rev 的 **Windows 命名管道**（`\\.\pipe\verge-mihomo*`）及旧版 TCP `9097` 控制接口，展开卡片即可直接切换 **规则 / 全局 / 直连** 模式与一键切换节点。
- **纯延迟简洁模式（隐私保护）**：一键开启「纯延迟简洁模式」，任务栏仅显示 **`● [延迟 ms] ⌃`**，同时隐藏客户端来源与出口地区并停止一切第三方 IP 地理查询。
- **高分笔记本自适应与防遮挡软件图标**：自动根据屏幕宽度与任务栏已开软件数量在 **标准 (236px) → 紧凑 (162px) → 超窄胶囊 (94px) → 自动隐身让位** 之间弹性缩放，彻底不遮挡任务栏软件图标。
- **新版本更新推送与一键覆盖升级**：自动检测 GitHub Releases 新版本，通过 Windows 系统通知弹窗、任务栏小胶囊蓝点与面板更新卡片推送提醒，支持自动走代理或直连一键下载并无感覆盖升级。
- **5 套磨砂主题**：支持 **跟随系统（自动明暗）**、**纯净浅色（珍珠白）**、**海盐冰蓝**、**薄荷青雾**、**深空磨砂** 实时换肤。
- **超低功耗设计**：零 `BlurEffect` 着色器、冻结画刷复用、位置脏检查（静止时 0 次 `SetWindowPos`）、自适应轮询（卡片收起 5s 休眠 / 展开 2s 实时刷新）。
- **独立安装包与完整卸载**：内置图形化安装程序（免管理员权限，支持直接覆盖升级、桌面/开始菜单快捷方式、开机自启与 Windows 系统「已安装的应用」一键卸载）。

---

## 安装与使用

### 方式一：直接下载安装（推荐）
1. 前往 [GitHub Releases](https://github.com/youxianhanbing/usefultoolbarfortizi/releases) 页面下载最新 `ProxyBar_Setup.exe`；
2. 双击运行，勾选桌面快捷方式与开机自启，点击 **「立即安装」**（需 Windows 10/11 + [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)）；
3. 安装完成后会自动贴靠在任务栏右侧托盘旁：
   - **左键点击胶囊**：向上展开/收起监控卡片
   - **点击延迟数字**：立刻重新测速
   - **右键点击胶囊或托盘图标**：切换 **纯延迟简洁模式**、**外观主题**、**胶囊尺寸**、**任务栏左右位置与 24px 微调**、**开机自启**

### 方式二：从源码自行编译

需要安装 **.NET 8.0 SDK**（Windows）：

```powershell
# 1. 发布单文件版主程序
dotnet publish src\ProxyBar\ProxyBar.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o publish_single

# 2. 打包独立单文件图形安装程序（输出到 dist\ProxyBar_Setup.exe）
dotnet publish installer\ProxyBarSetup.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o dist

# 3. 运行内置自动化自检
.\publish_single\ProxyBar.exe --self-test
```

---

## 项目结构

```text
ProxyBar/
├── assets/app.ico               # 多分辨率高分图标
├── src/ProxyBar/                # 主程序 (.NET 8 WPF，零第三方 NuGet 依赖)
│   ├── MainWindow.xaml(.cs)     # 任务栏内嵌胶囊与自适应布局
│   ├── FlyoutWindow.xaml(.cs)   # 向上弹出监控与控制卡片
│   ├── TaskbarDocker.cs         # Win32 Shell_TrayWnd 子窗口贴靠引擎
│   ├── ProxyService.cs          # 通用代理检测 + Clash Verge 命名管道/TCP 控制器
│   ├── ThemeManager.cs          # 5 套主题与冻结画刷缓存
│   └── SelfTester.cs            # 内置端到端自检套件
└── installer/                   # 单文件图形化安装与卸载程序
```

---

## 开源协议

本项目基于 [MIT License](LICENSE) 开源。
