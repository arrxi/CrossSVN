# CrossSVN

> [!IMPORTANT]
> **🤖 AI 生成项目声明（AI-Generated Project）**
>
> 本项目**完全由 AI 生成与迭代完成**——涵盖需求规格分析、跨平台客户端架构设计、C# / .NET 8 + Avalonia UI 界面代码、Windows 零 CRT 依赖原生 COM 外壳扩展（C++）、macOS 原生访达扩展（Swift `FinderSync`）、Linux 文件管理器扩展（Python / Desktop ServiceMenu）、矢量图标资产、多平台图形化安装程序封装脚本以及端到端自动化测试套件。
>
> 欢迎下载试用、Star、Fork 或通过 Issue 反馈交流！

**CrossSVN** 是一款免费、开源的跨平台图形化 Subversion（SVN）客户端，致力于在 **Windows 10/11**、**macOS（Apple Silicon / Intel）** 与 **Linux** 上提供一致的 TortoiseSVN 式操作体验：**文件管理器智能动态右键菜单 + 6 级文件状态角标 + 独立按需功能弹窗 + 全模态差异对比（代码 / 图片 / Excel 表格 / 二进制）**。

---

## 目录

1. [环境准备](#1-环境准备)
2. [安装与启用外壳集成](#2-安装与启用外壳集成)
3. [日常使用指南](#3-日常使用指南)
4. [命令行与自动化工具](#4-命令行与自动化工具)
5. [从源码编译与打包](#5-从源码编译与打包)
6. [开源协议](#6-开源协议)

---

## 1. 环境准备

CrossSVN 底层调用标准 Subversion（`svn`）命令行内核执行版本控制操作。使用前请确保系统已安装 `svn`（若未加入系统环境变量 `PATH`，也可在启动软件后前往 **「设置与控制中心 -> 偏好设置」** 手动指定 `svn` 可执行文件路径）：

- **Windows**：安装 [TortoiseSVN](https://tortoisesvn.net/)（安装时勾选 *Command line client tools*）、SlikSVN 或 VisualSVN 自带命令行工具。
- **macOS**：通过 Homebrew 安装（软件会自动识别 `/opt/homebrew/bin/svn` 与 `/usr/local/bin/svn`）：
  ```bash
  brew install subversion
  ```
- **Linux**：
  ```bash
  # Ubuntu / Debian
  sudo apt install subversion

  # Fedora / RHEL
  sudo dnf install subversion
  ```

---

## 2. 安装与启用外壳集成

### Windows（Windows 10 / Windows 11 x64）
- **安装程序（推荐）**：直接运行 `CrossSVN-Setup-win-x64.exe`，按向导完成安装。安装器会自动：
  1. 挂载免管理员的智能动态右键菜单（`IShellExtInit` + `IContextMenu`）；
  2. 注册 6 级高优先级资源管理器状态角标并启动后台缓存守护进程 `xsvn-daemon.exe`（若本机已装有 TortoiseSVN，向导与控制中心会提供角标共存让位开关，防止双客户端抢占系统槽位）。
- **便携压缩包**：解压 `CrossSVN-win-x64.zip` 后运行 `CrossSVN.exe`，在首页点击 **「一键注册当前用户右键菜单」** 和 **「一键启用文件状态角标」** 即可。
  > 提示：在 Windows 11 默认新版右键菜单下，可通过 `Shift + 右键` 或点击「显示更多选项」打开完整动态菜单。

### macOS（Apple Silicon `osx-arm64` / Intel `osx-x64`）
1. 双击运行 `CrossSVN-Setup-osx-arm64.pkg`（M 系列芯片）或 `CrossSVN-Setup-osx-x64.pkg`（Intel 芯片），将应用安装至 `/Applications/CrossSVN.app`（或在 Mac 本机使用 `./scripts/pack-macos-app.sh osx-arm64 --install` 构建部署以嵌入原生 Swift `FinderSync` 扩展）。
2. 首次启动 **CrossSVN** 后，前往 **「系统设置 -> 通用 -> 登录项与扩展 -> 访达扩展（Finder Extensions）」**，勾选启用 **CrossSVN**。
3. 启用后即可在访达（Finder）中直接查看受控文件状态角标，并在文件、文件夹或目录空白处右键使用动态菜单。
4. **便捷卸载**：点击顶部菜单 **`CrossSVN -> 卸载 CrossSVN...`**（或控制中心 **「🗑️ 彻底卸载 CrossSVN...」**），也可直接将 `/Applications/CrossSVN.app` 拖入废纸篓（后台守护与自启项会自动清理）。

### Linux（`linux-x64`）
- **Debian / Ubuntu 安装包（推荐，自动关联 `subversion` 与 `python3-nautilus`）**：
  ```bash
  sudo apt update
  sudo apt install ./CrossSVN-Setup-linux-x64.deb
  ```
- **通用自解压图形安装包**：
  ```bash
  chmod +x CrossSVN-Setup-linux-x64.run
  ./CrossSVN-Setup-linux-x64.run
  ```
- **可选文件管理器扩展依赖**（使用 `.run` 或便携压缩包安装时，用于实时显示 SVN 状态角标与动态菜单，必须带 `sudo` 执行）：
  ```bash
  # Ubuntu / Debian GNOME Files (Nautilus，含 Ubuntu 24.04 / 26.04)
  sudo apt update && sudo apt install -y python3-nautilus && nautilus -q

  # Cinnamon Nemo（未装 nemo-python 时亦自带原生 .nemo_action 级联菜单）
  sudo apt update && sudo apt install -y nemo-python && nemo -q
  ```
- **便捷卸载**：可在软件控制中心点击 **「🗑️ 彻底卸载 CrossSVN...」**、在应用菜单/桌面图标上**右键点击「卸载 CrossSVN」**，或通过系统软件中心 / `crosssvn-uninstall` 一键卸载。

---

## 3. 日常使用指南

CrossSVN 采用与 TortoiseSVN 一致的**按目标状态动态裁剪右键菜单**设计——当前最高频的 1～3 个操作直接显示在右键一级外层，其余可用操作收纳于 **`CrossSVN ▸`** 子菜单中：

### ① 检出代码（Checkout）
- 在任意**尚未纳入版本控制的普通文件夹**（或文件夹空白处）点右键 ➔ 直接点击 **`SVN 检出 (Checkout)...`**。
- 输入仓库地址（如 `https://...` 或 `svn://...`）。若首次访问或当前缓存账号权限不足，会自动弹出**账号密码认证窗口**并加密保存凭据；同时支持展开远端目录树进行**可视化稀疏检出（Sparse Checkout）**。

### ② 更新与提交（Update & Commit）
- 在**已受控的工作副本文件夹**上点右键（此时菜单会自动隐藏 `检出`）：
  - 点击 **`SVN 更新 (Update)`**：实时展示传输速率、累计流量与变更文件明细；若更新产生冲突可直接在结果窗双击冲突行处理。
  - 点击 **`SVN 提交 (Commit)...`**：支持勾选未受控新文件一并添加提交、按变更列表（Changelist）分组、局部代码块提交（Restore after commit）、读取 `tsvn:*` / `bugtraq:*` 日志模板规则，以及双击任意文件实时预览差异。

### ③ 添加、撤销添加与忽略（Add / Undo Add / Ignore）
- **未受控新文件/新目录**：右键一级菜单直接显示 **`SVN 添加 (Add)`**、**`加入忽略列表 (Ignore)...`**、**`SVN 提交 (Commit)...`**：
  - 点击 **`加入忽略列表 (Ignore)...`**：可选择**按精确名称忽略**、**按扩展名忽略同类文件（如 `*.log`）** 或**自定义通配符**，支持写入当前目录 `svn:ignore` 或可向下继承的 `svn:global-ignores`。
- **已添加但未提交（`Added` 蓝加号角标）**：右键一级菜单会配对显示 **`SVN 撤销添加 (Undo Add)`**，一键解除版本控制追踪并 **100% 保留本地文件不丢失**（即使对混合目录执行也绝不会误还原已修改的受控文件）。

### ④ 全模态差异对比（Diff）
- **单文件与本地基准对比**：在已修改（`Modified`）文件上右键 ➔ 点击 **`SVN 对比差异 (Diff)...`**。软件会自动按文件类型打开对应对比器：
  - **代码/文本**：语法高亮双栏对比与行内编辑；
  - **图片（`.png` / `.jpg` / `.webp` / `.bmp` 等）**：双图同步缩放平移、洋葱皮透明度叠加、卷帘分割擦除与 RGB 像素差异高亮；
  - **电子表格（`.xlsx` / `.xls` / `.csv` / `.tsv`）**：免装 Office 直接按主键与行列定位单元格增删改；
  - **二进制文件**：双栏十六进制（Hex）字节差异对比。
  - *外部工具联动*：可在「控制中心 -> 偏好设置」中一键切换优先调用 **VS Code / Beyond Compare / Meld** 或自定义对比工具。
- **同目录任意两文件直接互比**：同时框选 2 个文件 ➔ 右键 ➔ 点击 **`对比所选两个文件 (Diff)...`**。
- **跨目录两步对比**：先在第 1 个文件上右键 ➔ `CrossSVN` ➔ **`设为左侧对比文件`**，再到另一目录的第 2 个文件上右键 ➔ **`与已选左侧文件对比...`**。

### ⑤ 冲突解决、安全还原与分支协作
- **冲突处理（`Conflicted`）**：冲突文件/目录右键一级置顶 **`SVN 解决冲突 (Resolve)...`**，内置可视化三方合并编辑器与二进制资产冲突决策卡。
- **安全还原（Safe Revert）**：执行 **`SVN 安全还原 (Revert)...`** 时默认先将本地修改自动备份至系统废纸篓/安全备份目录，防止误操作导致未提交代码永久丢失。
- **更多完整工具（位于 `CrossSVN ▸` 子菜单）**：
  - **历史与溯源**：`查看日志 (Show Log)`（支持 SQLite 离线缓存检索与批量导出增量文件）、`代码逐行溯源 (Blame)`、`分支演进图谱与统计 (Revision Graph)`、`对比版本与增量包 (Compare)`；
  - **分支与合并**：`版本浏览器 (Repo-Browser)`、`分支与标签 (Branch/Tag)`、`切换分支 (Switch)`、`三模式合并向导 (Merge)`、`搁置与补丁 (Shelve/Patch)`；
  - **锁与维护**：二进制美术资源 `获取排他锁 (Get Lock)` / `释放锁 (Release Lock)`、`属性与元数据检视器 (Properties)`、`深度清理 (Clean up)`、`重定位与导入导出 (Maintenance)`、`托盘仓库监控器 (Project Monitor)`。

---

## 4. 命令行与自动化工具

### 图形弹窗命令行路由（兼容 TortoiseSVN 调用习惯）
支持现代 `--command` 参数、TortoiseSVN 传统 `/command:` 参数（多路径以 `*` 分隔）以及 `tsvncmd:` / `xsvncmd:` 浏览器协议唤醒：

```bash
# 现代参数格式
CrossSVN --command commit --path "/path/to/working_copy"
CrossSVN --command diff --path "/path/to/left.json*/path/to/right.json"

# 兼容 TortoiseSVN 脚本调用格式
CrossSVN /command:update /path:"D:\Projects\GameClient" /closeonend:1
CrossSVN /command:log /path:"D:\Projects\GameClient"
```

支持的常用命令标识：`checkout`、`update`、`commit`、`add`、`undoadd`、`ignore`、`diff`、`selectdiffleft`、`diffwithleft`、`log`、`repobrowser`、`repostatus`、`resolve`、`revert`、`cleanup`、`lock`、`unlock`、`branch`、`switch`、`merge`、`properties`、`blame`、`shelve`、`applypatch`、`comparerevisions`、`revisiongraph`、`monitor`、`maintenance`、`settings`。

### 构建流水线版本宏注入工具 `xsubwcrev`
用于在 CI/CD 或本地编译前将工作副本版本号、提交时间、混合修订与脏状态自动替换写入源码头文件（兼容 `SubWCRev` 常用宏如 `$WCREV$`、`$WCDATE$`、`$WCRANGE$`、`$WCMODS?1:0$` 及 `.subwcrevignore`）：

```bash
xsubwcrev <工作副本根目录> <输入模板文件> <输出目标文件>
```

---

## 5. 从源码编译与打包

构建要求：已安装 **.NET 8.0 SDK**（或更高版本 SDK，项目已配置 `RollForward` 兼容）。

```powershell
# 1. 编译全解决方案
dotnet build CrossSvn.sln -c Release

# 2. 直接运行控制中心界面
dotnet run --project src/CrossSvn.Gui -c Release

# 3. 运行全量端到端测试（需本机 PATH 中包含 svn 与 svnadmin）
dotnet test CrossSvn.sln -c Release

# 4. 一键构建全平台自包含发行包与原生安装程序（输出至 dist/ 目录）
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\publish-all.ps1
```

若在 **macOS** 本机开发调试，也可直接运行脚本编译包含原生 Swift `FinderSync.appex` 的应用包并一键部署到 `/Applications`：

```bash
./scripts/pack-macos-app.sh osx-arm64 --install
```

---

## 6. 开源协议

本项目基于 [MIT License](LICENSE) 开源协议发布。

