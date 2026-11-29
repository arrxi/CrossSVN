import Cocoa
import Darwin
import FinderSync
import notify

/// macOS Native Thin Shell Extension (`ShellExt` in PRD Section 2 & Section 6).
/// Zero SVN/SQLite logic inside Finder process: communicates strictly over Unix Domain Socket
/// with short bounded timeouts, newline-delimited stream framing, 50ms sliding-window batching,
/// automatic `PENDING` retry, and instant Darwin `notify_post` live-refresh from `xsvn-daemon`.
@objc(CrossSvnFinderSync)
final class CrossSvnFinderSync: FIFinderSync {

    private let homePath: String
    private let socketPath: String
    private let portFilePath: String
    private let badgeQueue = DispatchQueue(label: "io.crosssvn.findersync.batch")
    private var pendingBadgePaths = Set<String>()
    private var flushScheduled = false
    private var observedDirs = Set<String>()
    private var trackedPathsByDir = [String: Set<String>]()
    private var retryCounts = [String: Int]()
    private var notifyToken: Int32 = 0
    private var lastMenuTargets = [String]()
    private var lastMenuKind: FIMenuKind = .contextualMenuForItems
    private var lastDaemonSpawnTime: TimeInterval = 0

    private static let badgeNotifyName = "io.crosssvn.badges.updated"
    private static let maxBatchSize = 64
    private static let maxPendingRetries = 5

    // Stable command table indexed by integer `tag` (Apple's FinderSync XPC bridge strips
    // `NSMenuItem.representedObject`, whereas `tag`, `title`, and `action` always survive).
    private static let commandSpecs: [(id: String, title: String, icon: String)] = [
        ("checkout", "SVN 检出 (Checkout)...", "square.and.arrow.down"),
        ("update", "SVN 更新 (Update)", "arrow.down.circle"),
        ("commit", "SVN 提交 (Commit)...", "arrow.up.circle"),
        ("add", "SVN 添加 (Add)", "plus.circle"),
        ("undoadd", "SVN 撤销添加 (Undo Add)", "minus.circle"),
        ("ignore", "加入忽略列表 (Ignore)...", "eye.slash"),
        ("resolve", "SVN 解决冲突 (Resolve)...", "exclamationmark.triangle"),
        ("get_lock", "SVN 获取排他锁 (Get Lock)...", "lock"),
        ("release_lock", "SVN 释放锁 (Release Lock)...", "lock.open"),
        ("show_log", "SVN 查看日志 (Show Log)...", "clock"),
        ("repo_browser", "SVN 版本浏览器 (Repo-Browser)...", "folder"),
        ("check_mods", "SVN 检查修改 (Check Modifications)...", "magnifyingglass"),
        ("revert", "SVN 安全还原 (Revert)...", "arrow.uturn.backward"),
        ("cleanup", "SVN 深度清理 (Clean up)...", "sparkles"),
        ("diff", "SVN 对比差异 (Diff)...", "arrow.left.and.right"),
        ("selectdiffleft", "设为左侧对比文件 (Select Left for Diff)", "sidebar.left"),
        ("diffwithleft", "与已选左侧文件对比 (Compare with Left)...", "rectangle.split.2x1"),
        ("comparerevisions", "SVN 对比版本与增量包 (Compare)...", "doc.on.doc"),
        ("branch", "SVN 分支与标签 (Branch·Tag)...", "arrow.triangle.branch"),
        ("switch", "SVN 切换分支 (Switch)...", "arrow.left.arrow.right"),
        ("merge", "SVN 三模式合并向导 (Merge)...", "arrow.triangle.merge"),
        ("properties", "SVN 属性与元数据 (Properties)...", "list.bullet.rectangle"),
        ("blame", "SVN 代码逐行溯源 (Blame)...", "person.text.rectangle"),
        ("shelve", "SVN 搁置与补丁 (Shelve·Patch)...", "tray.and.arrow.down"),
        ("revisiongraph", "SVN 分支演进图谱 (Revision Graph)...", "chart.bar.xaxis"),
        ("maintenance", "SVN 重定位与导入导出 (Maintenance)...", "wrench.and.screwdriver"),
        ("monitor", "SVN 托盘仓库监控器 (Project Monitor)...", "bell"),
        ("settings", "SVN 设置与控制中心 (Settings)...", "gearshape")
    ]

    private static let commandIndexById: [String: Int] = {
        var map = [String: Int]()
        for (idx, spec) in commandSpecs.enumerated() {
            map[spec.id] = idx + 1
        }
        return map
    }()

    private static let commandIdByTitle: [String: String] = {
        var map = [String: String]()
        for spec in commandSpecs {
            map[spec.title] = spec.id
        }
        return map
    }()

    override init() {
        let realHome: String
        if let pw = getpwuid(getuid()), let dirPtr = pw.pointee.pw_dir {
            realHome = String(cString: dirPtr)
        } else {
            realHome = ""
        }
        self.homePath = realHome.isEmpty ? FileManager.default.homeDirectoryForCurrentUser.path : realHome
        self.socketPath = "\(self.homePath)/.crosssvn/ipc.sock"
        self.portFilePath = "\(self.homePath)/.crosssvn/ipc.port"
        super.init()

        let ctrl = FIFinderSyncController.default()
        refreshMonitoredRoots(ctrl)

        // Register high-contrast colored SF Symbol badge images for all 7 SVN badge states
        registerColoredBadge(ctrl, id: "NORMAL", symbol: "checkmark.circle.fill", color: .systemGreen, label: "Normal")
        registerColoredBadge(ctrl, id: "MODIFIED", symbol: "exclamationmark.circle.fill", color: .systemRed, label: "Modified")
        registerColoredBadge(ctrl, id: "CONFLICTED", symbol: "exclamationmark.triangle.fill", color: .systemOrange, label: "Conflicted")
        registerColoredBadge(ctrl, id: "LOCKED", symbol: "lock.circle.fill", color: .systemYellow, label: "Locked")
        registerColoredBadge(ctrl, id: "NEEDS_LOCK", symbol: "lock.slash.fill", color: .systemGray, label: "Needs Lock")
        registerColoredBadge(ctrl, id: "ADDED", symbol: "plus.circle.fill", color: .systemBlue, label: "Added")
        registerColoredBadge(ctrl, id: "DELETED", symbol: "xmark.circle.fill", color: .systemRed, label: "Deleted")

        // Subscribe to Darwin kernel notifications posted by `xsvn-daemon` whenever WC badges seed or change
        _ = notify_register_dispatch(Self.badgeNotifyName, &notifyToken, badgeQueue) { [weak self] _ in
            self?.handleDaemonBadgesUpdatedNotification()
        }
    }

    deinit {
        if notifyToken != 0 {
            notify_cancel(notifyToken)
        }
    }

    private func refreshMonitoredRoots(_ ctrl: FIFinderSyncController) {
        var candidates = [String]()
        candidates.append(normalizePath(self.homePath))
        candidates.append("/Volumes")

        let cfgPath = "\(self.homePath)/.crosssvn/config.json"
        if let data = try? Data(contentsOf: URL(fileURLWithPath: cfgPath)),
           let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
           let wcs = obj["WorkingCopies"] as? [[String: Any]] {
            for wc in wcs {
                if let p = wc["Path"] as? String, !p.isEmpty {
                    candidates.append(normalizePath(p))
                }
            }
        }

        // Deduplicate and drop child paths already covered by an ancestor root (avoids nested directoryURLs quirks)
        let sorted = Array(Set(candidates)).sorted { $0.count < $1.count }
        var minimal = [String]()
        for path in sorted {
            let covered = minimal.contains { parent in
                path == parent || path.hasPrefix(parent == "/" ? "/" : parent + "/")
            }
            if !covered {
                minimal.append(path)
            }
        }

        let urls = Set(minimal.map { URL(fileURLWithPath: $0, isDirectory: true) })
        if ctrl.directoryURLs != urls {
            ctrl.directoryURLs = urls
        }
    }

    private func registerColoredBadge(_ ctrl: FIFinderSyncController, id: String, symbol: String, color: NSColor, label: String) {
        guard var img = NSImage(systemSymbolName: symbol, accessibilityDescription: label) else { return }
        if #available(macOS 12.0, *) {
            let cfg = NSImage.SymbolConfiguration(paletteColors: [.white, color])
            if let configured = img.withSymbolConfiguration(cfg) {
                img = configured
            }
        }
        img.isTemplate = false
        ctrl.setBadgeImage(img, label: label, forBadgeIdentifier: id)
    }

    override var toolbarItemName: String { "CrossSVN" }
    override var toolbarItemToolTip: String { "针对当前访达目录执行 SVN 操作" }
    override var toolbarItemImage: NSImage {
        NSImage(systemSymbolName: "arrow.triangle.branch", accessibilityDescription: "CrossSVN")!
    }

    override func beginObservingDirectory(at url: URL) {
        let dirPath = normalizePath(url.path)
        badgeQueue.async {
            self.observedDirs.insert(dirPath)
            var set = self.trackedPathsByDir[dirPath] ?? Set<String>()
            set.insert(dirPath)
            self.trackedPathsByDir[dirPath] = set
        }
        sendAsyncIpc(["event": "ObserveDirectory", "params": ["dir": dirPath, "active": true]])
    }

    override func endObservingDirectory(at url: URL) {
        let dirPath = normalizePath(url.path)
        badgeQueue.async {
            self.observedDirs.remove(dirPath)
            self.trackedPathsByDir.removeValue(forKey: dirPath)
        }
        sendAsyncIpc(["event": "ObserveDirectory", "params": ["dir": dirPath, "active": false]])
    }

    override func requestBadgeIdentifier(for url: URL) {
        let path = normalizePath(url.path)
        let parent = normalizePath(url.deletingLastPathComponent().path)
        badgeQueue.async {
            self.pendingBadgePaths.insert(path)
            if self.observedDirs.contains(parent) {
                self.trackedPathsByDir[parent, default: Set<String>()].insert(path)
            }
            self.scheduleBatchFlushIfNeeded(delayMs: 40)
        }
    }

    private func handleDaemonBadgesUpdatedNotification() {
        DispatchQueue.main.async {
            self.refreshMonitoredRoots(FIFinderSyncController.default())
        }

        // Refresh all currently observed directories and their visible items
        var refreshPaths = Set<String>()
        for dir in observedDirs {
            refreshPaths.insert(dir)
            if let tracked = trackedPathsByDir[dir] {
                refreshPaths.formUnion(tracked)
            }
        }

        guard !refreshPaths.isEmpty else { return }
        retryCounts.removeAll()
        pendingBadgePaths.formUnion(refreshPaths)
        scheduleBatchFlushIfNeeded(delayMs: 30)
    }

    private func scheduleBatchFlushIfNeeded(delayMs: Int) {
        guard !flushScheduled else { return }
        flushScheduled = true

        badgeQueue.asyncAfter(deadline: .now() + .milliseconds(delayMs)) {
            let batch = Array(self.pendingBadgePaths)
            self.pendingBadgePaths.removeAll()
            self.flushScheduled = false
            guard !batch.isEmpty else { return }
            self.queryAndApplyBadges(paths: batch)
        }
    }

    private func isInsideLocalWorkingCopy(_ rawPath: String) -> Bool {
        if rawPath.contains("/.svn/") || rawPath.hasSuffix("/.svn") {
            return false
        }
        var isDir: ObjCBool = false
        let exists = FileManager.default.fileExists(atPath: rawPath, isDirectory: &isDir)
        var cur = (exists && isDir.boolValue) ? normalizePath(rawPath) : normalizePath((rawPath as NSString).deletingLastPathComponent)
        while !cur.isEmpty {
            let wcDb = (cur as NSString).appendingPathComponent(".svn/wc.db")
            if FileManager.default.fileExists(atPath: wcDb) {
                return true
            }
            if cur == "/" { break }
            let parent = normalizePath((cur as NSString).deletingLastPathComponent)
            if parent == cur { break }
            cur = parent
        }
        return false
    }

    override func menu(for menuKind: FIMenuKind) -> NSMenu {
        let menu = NSMenu(title: "CrossSVN")
        let ctrl = FIFinderSyncController.default()
        var targets = [String]()
        if menuKind == .contextualMenuForContainer || menuKind == .toolbarItemMenu {
            if let targeted = ctrl.targetedURL()?.path {
                targets = [targeted]
            } else {
                targets = (ctrl.selectedItemURLs() ?? []).map(\.path)
            }
        } else {
            targets = (ctrl.selectedItemURLs() ?? []).map(\.path)
            if targets.isEmpty, let targeted = ctrl.targetedURL()?.path {
                targets = [targeted]
            }
        }
        guard !targets.isEmpty else { return menu }

        // S0: Hide all SVN actions inside `.svn` metadata directories
        if targets.contains(where: { $0.contains("/.svn/") || $0.hasSuffix("/.svn") }) {
            return menu
        }

        lastMenuKind = menuKind
        lastMenuTargets = targets

        let source = menuKind == .toolbarItemMenu ? "toolbar" : "context_menu"
        let response = sendSyncIpcWithHardTimeout(
            ["method": "BuildContextMenu", "params": ["selected_paths": targets, "source": source, "platform": "macos"]],
            timeoutMs: 45
        )

        if let topMenuDtos = response?["top_menu"] as? [[String: Any]],
           let subMenuDtos = response?["sub_menu"] as? [[String: Any]] {
            for dto in topMenuDtos {
                guard let cmd = dto["id"] as? String else { continue }
                if cmd == "-" {
                    menu.addItem(NSMenuItem.separator())
                } else {
                    menu.addItem(makeMenuItem(cmd: cmd, customTitle: dto["title"] as? String))
                }
            }

            if !subMenuDtos.isEmpty {
                let subHolder = NSMenuItem(title: "CrossSVN", action: nil, keyEquivalent: "")
                if let img = NSImage(systemSymbolName: "arrow.triangle.branch", accessibilityDescription: "CrossSVN") {
                    subHolder.image = img
                }
                let subMenu = NSMenu(title: "CrossSVN")
                for dto in subMenuDtos {
                    guard let cmd = dto["id"] as? String else { continue }
                    if cmd == "-" {
                        subMenu.addItem(NSMenuItem.separator())
                    } else {
                        subMenu.addItem(makeMenuItem(cmd: cmd, customTitle: dto["title"] as? String))
                    }
                }
                subHolder.submenu = subMenu
                menu.addItem(subHolder)
            }
            return menu
        }

        // Offline fallback while daemon is waking up: still strictly respects inside-WC vs non-WC state!
        let anyInsideWc = targets.contains(where: { isInsideLocalWorkingCopy($0) })
        let fallbackTop: [String]
        let fallbackSub: [String]
        if anyInsideWc {
            fallbackTop = ["update", "commit"]
            fallbackSub = ["diff", "show_log", "repo_browser", "check_mods", "revert", "cleanup", "settings"]
        } else {
            var isDir: ObjCBool = false
            let singleDir = targets.count == 1 && FileManager.default.fileExists(atPath: targets[0], isDirectory: &isDir) && isDir.boolValue
            fallbackTop = singleDir ? ["checkout"] : (targets.count == 2 ? ["diff"] : [])
            fallbackSub = singleDir ? ["repo_browser", "maintenance", "monitor", "settings"] : ["repo_browser", "settings"]
        }

        let topItems: [String] = (response?["top_items"] as? [String]) ?? fallbackTop
        let subItems: [String] = (response?["submenu_items"] as? [String]) ?? fallbackSub

        for cmd in topItems {
            menu.addItem(makeMenuItem(cmd: cmd, customTitle: nil))
        }

        if !subItems.isEmpty {
            let subHolder = NSMenuItem(title: "CrossSVN", action: nil, keyEquivalent: "")
            if let img = NSImage(systemSymbolName: "arrow.triangle.branch", accessibilityDescription: "CrossSVN") {
                subHolder.image = img
            }
            let subMenu = NSMenu(title: "CrossSVN")
            for cmd in subItems {
                subMenu.addItem(makeMenuItem(cmd: cmd, customTitle: nil))
            }
            subHolder.submenu = subMenu
            menu.addItem(subHolder)
        }

        return menu
    }

    private func makeMenuItem(cmd: String, customTitle: String?) -> NSMenuItem {
        let tag = Self.commandIndexById[cmd] ?? 0
        let spec = tag > 0 ? Self.commandSpecs[tag - 1] : (id: cmd, title: cmd, icon: "arrow.triangle.branch")
        let effectiveTitle = (customTitle?.isEmpty == false) ? customTitle! : spec.title
        let item = NSMenuItem(title: effectiveTitle, action: #selector(handleMenuCommand(_:)), keyEquivalent: "")
        item.tag = tag
        if let img = NSImage(systemSymbolName: spec.icon, accessibilityDescription: effectiveTitle) {
            item.image = img
        }
        item.target = self
        return item
    }

    @objc private func handleMenuCommand(_ sender: NSMenuItem) {
        let cmd: String
        if sender.tag > 0 && sender.tag <= Self.commandSpecs.count {
            cmd = Self.commandSpecs[sender.tag - 1].id
        } else if let mapped = Self.commandIdByTitle[sender.title] {
            cmd = mapped
        } else if !sender.title.isEmpty {
            cmd = sender.title
        } else {
            return
        }

        let ctrl = FIFinderSyncController.default()
        var targets = [String]()
        if lastMenuKind == .contextualMenuForContainer || lastMenuKind == .toolbarItemMenu {
            if let targeted = ctrl.targetedURL()?.path {
                targets = [targeted]
            } else {
                targets = lastMenuTargets
            }
        } else {
            targets = (ctrl.selectedItemURLs() ?? []).map(\.path)
            if targets.isEmpty, let targeted = ctrl.targetedURL()?.path {
                targets = [targeted]
            }
            if targets.isEmpty {
                targets = lastMenuTargets
            }
        }
        sendAsyncIpc(["method": "OpenDialog", "params": ["command": cmd, "paths": targets]])
    }

    private func queryAndApplyBadges(paths: [String]) {
        var retryLater = [String]()
        var updates = [(String, String)]()

        var idx = 0
        while idx < paths.count {
            let end = min(idx + Self.maxBatchSize, paths.count)
            let chunk = Array(paths[idx..<end])
            idx = end

            guard let resp = sendSyncIpcWithHardTimeout(
                ["event": "RequestBadges", "params": ["paths": chunk]],
                timeoutMs: 60
            ),
            let badges = resp["badges"] as? [String: String] else {
                // Daemon may just be waking up — retry once after a short delay
                for p in chunk {
                    let count = retryCounts[p, default: 0]
                    if count < 2 {
                        retryCounts[p] = count + 1
                        retryLater.append(p)
                    }
                }
                continue
            }

            for p in chunk {
                let state = badges[p]
                if state == "PENDING" {
                    let count = retryCounts[p, default: 0]
                    if count < Self.maxPendingRetries {
                        retryCounts[p] = count + 1
                        retryLater.append(p)
                    }
                    continue
                }

                retryCounts.removeValue(forKey: p)
                let applied: String
                if let s = state, !s.isEmpty, s != "NONE" {
                    applied = s
                } else {
                    applied = ""
                }
                updates.append((p, applied))
            }
        }

        if !updates.isEmpty {
            DispatchQueue.main.async {
                let ctrl = FIFinderSyncController.default()
                for (path, badgeId) in updates {
                    ctrl.setBadgeIdentifier(badgeId, for: URL(fileURLWithPath: path))
                }
            }
        }

        if !retryLater.isEmpty {
            badgeQueue.asyncAfter(deadline: .now() + .milliseconds(180)) {
                self.pendingBadgePaths.formUnion(retryLater)
                self.scheduleBatchFlushIfNeeded(delayMs: 20)
            }
        }
    }

    private func tryWakeDaemonIfNeeded() {
        let now = Date().timeIntervalSince1970
        guard now - lastDaemonSpawnTime > 8.0 else { return }
        lastDaemonSpawnTime = now

        // Locate parent CrossSVN.app/Contents/MacOS/xsvn-daemon
        let appexUrl = Bundle.main.bundleURL
        let parentMacOs = appexUrl
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .appendingPathComponent("MacOS/xsvn-daemon")
        let candidate = FileManager.default.isExecutableFile(atPath: parentMacOs.path)
            ? parentMacOs.path
            : "/Applications/CrossSVN.app/Contents/MacOS/xsvn-daemon"
        guard FileManager.default.isExecutableFile(atPath: candidate) else { return }

        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: candidate)
        proc.arguments = ["--background"]
        proc.standardInput = FileHandle.nullDevice
        proc.standardOutput = FileHandle.nullDevice
        proc.standardError = FileHandle.nullDevice
        try? proc.run()
    }

    private func sendAsyncIpc(_ payload: [String: Any]) {
        DispatchQueue.global(qos: .utility).async {
            _ = self.sendSyncIpcWithHardTimeout(payload, timeoutMs: 40)
        }
    }

    private func openDaemonSocket(timeoutMs: Int) -> Int32 {
        var tv = timeval(
            tv_sec: timeoutMs / 1000,
            tv_usec: __darwin_suseconds_t((timeoutMs % 1000) * 1000)
        )

        // Primary path for sandboxed macOS FinderSync: loopback TCP (`127.0.0.1:<port>` from `~/.crosssvn/ipc.port`)
        if let rawPort = try? String(contentsOfFile: portFilePath, encoding: .utf8),
           let port = UInt16(rawPort.trimmingCharacters(in: .whitespacesAndNewlines)),
           port > 0 {
            let tcpFd = socket(AF_INET, SOCK_STREAM, 0)
            if tcpFd >= 0 {
                setsockopt(tcpFd, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))
                setsockopt(tcpFd, SOL_SOCKET, SO_SNDTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))
                var one: Int32 = 1
                setsockopt(tcpFd, IPPROTO_TCP, TCP_NODELAY, &one, socklen_t(MemoryLayout<Int32>.size))

                var sin = sockaddr_in()
                sin.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
                sin.sin_family = sa_family_t(AF_INET)
                sin.sin_port = port.bigEndian
                sin.sin_addr = in_addr(s_addr: inet_addr("127.0.0.1"))

                let rc = withUnsafePointer(to: &sin) {
                    $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                        connect(tcpFd, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
                    }
                }
                if rc == 0 {
                    return tcpFd
                }
                close(tcpFd)
            }
        }

        // Fallback for non-sandboxed environments: Unix Domain Socket (`~/.crosssvn/ipc.sock`)
        let fd = socket(AF_UNIX, SOCK_STREAM, 0)
        guard fd >= 0 else { return -1 }

        setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))
        setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))

        var addr = sockaddr_un()
        addr.sun_family = sa_family_t(AF_UNIX)
        let pathBytes = socketPath.utf8CString
        guard pathBytes.count <= MemoryLayout.size(ofValue: addr.sun_path) else {
            close(fd)
            return -1
        }
        withUnsafeMutablePointer(to: &addr.sun_path) { ptr in
            ptr.withMemoryRebound(to: CChar.self, capacity: pathBytes.count) { dst in
                for i in 0..<pathBytes.count { dst[i] = pathBytes[i] }
            }
        }

        let addrLen = socklen_t(MemoryLayout<sockaddr_un>.size)
        let connected = withUnsafePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { connect(fd, $0, addrLen) }
        }
        if connected == 0 {
            return fd
        }
        close(fd)
        return -1
    }

    private func sendSyncIpcWithHardTimeout(_ payload: [String: Any], timeoutMs: Int) -> [String: Any]? {
        guard let jsonData = try? JSONSerialization.data(withJSONObject: payload),
              var lineData = String(data: jsonData, encoding: .utf8)?.appending("\n").data(using: .utf8) else {
            return nil
        }

        let fd = openDaemonSocket(timeoutMs: timeoutMs)
        guard fd >= 0 else {
            tryWakeDaemonIfNeeded()
            return nil
        }
        defer { close(fd) }

        // Write full NDJSON request frame
        let totalToSend = lineData.count
        var sentTotal = 0
        let sendOk = lineData.withUnsafeMutableBytes { rawBuf -> Bool in
            guard let base = rawBuf.baseAddress else { return false }
            while sentTotal < totalToSend {
                let n = send(fd, base.advanced(by: sentTotal), totalToSend - sentTotal, 0)
                if n <= 0 { return false }
                sentTotal += n
            }
            return true
        }
        guard sendOk else { return nil }

        // Read complete newline-delimited JSON response (handles responses > 16 KB cleanly)
        var acc = Data()
        var chunk = [UInt8](repeating: 0, count: 8192)
        let newlineByte: UInt8 = 0x0A
        while acc.count < 524_288 {
            let n = recv(fd, &chunk, chunk.count, 0)
            if n <= 0 { break }
            acc.append(contentsOf: chunk[0..<n])
            if let nlIdx = acc.firstIndex(of: newlineByte) {
                acc = acc.prefix(upTo: nlIdx)
                break
            }
        }

        guard !acc.isEmpty else { return nil }
        return (try? JSONSerialization.jsonObject(with: acc)) as? [String: Any]
    }

    private func normalizePath(_ raw: String) -> String {
        if raw == "/" { return "/" }
        var p = raw
        while p.count > 1 && p.hasSuffix("/") {
            p.removeLast()
        }
        return p
    }
}
