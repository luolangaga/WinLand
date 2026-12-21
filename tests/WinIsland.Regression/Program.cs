using System.IO.Compression;
using System.Text.Json;
using WinIsland.Core;
using WinIsland.Core.Plugins;
using WinIsland.Island;

var root = Path.Combine(AppContext.BaseDirectory, "WinIsland-regression-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
int passed = 0;
async Task Check(string name, Func<Task> test)
{
    await test();
    Console.WriteLine("PASS " + name);
    passed++;
}
void Require(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}
string Dir(string name) { var path = Path.Combine(root, name); Directory.CreateDirectory(path); return path; }
PluginManifest Manifest(string version) => new() { Id = "test-plugin", Name = "Test", Version = version, EntryDll = "Test.dll", ApiVersion = 2 };
void Installed(string directory, string version)
{
    Directory.CreateDirectory(directory);
    File.WriteAllText(Path.Combine(directory, "plugin.json"), JsonSerializer.Serialize(new {
        id = "test-plugin", name = "Test", version, entry_dll = "Test.dll", api_version = 2 }));
    File.WriteAllText(Path.Combine(directory, "Test.dll"), version);
}
try
{
    await Check("Fluent motion is monotonic and matches the compositor curve", () => {
        double last = 0;
        for (int i = 0; i <= 1000; i++)
        {
            double u = i / 1000d;
            double time = 3 * .2 * u * (1 - u) + u * u * u;
            double progress = MotionCurve.Ease(time);
            Require(progress >= last && progress <= 1, "Motion overshoot or reversal");
            Require(Math.Abs(progress - u * u * (3 - 2 * u)) < 1e-6, "Curve mismatch");
            last = progress;
        }
        Require(MotionCurve.Ease(-1) == 0 && MotionCurve.Ease(2) == 1, "Late frame must settle");
        return Task.CompletedTask;
    });
    await Check("Taskbar retries while Explorer settles and recovers after a layout change", () => {
        var recovery = new TaskbarRecovery();
        long now = 100;
        recovery.Restart(now);
        foreach (int delay in new[] { 750, 2000, 5000, 10000, 30000 })
        {
            Require(recovery.Due(now), "Missed taskbar probe");
            recovery.Probed(now, delay != 10000);
            now += delay;
            Require(!recovery.Due(now - 1), "Taskbar polled too early");
        }
        recovery.Restart(now - 500);
        Require(recovery.Due(now - 500), "New taskbar must bypass idle interval");
        Require(!TaskbarRecovery.Drifted(1, -1, 0, 0), "DPI rounding jitter");
        Require(TaskbarRecovery.Drifted(150, -48, 0, 0) && TaskbarRecovery.Drifted(0, 0, 2, 0), "Missed displacement");
        return Task.CompletedTask;
    });
    await Check("Concurrent settings persist a complete snapshot", async () => {
        var dir = Dir("concurrent");
        using var store = new SettingsService(dir, (message, error) => Console.WriteLine(message + ": " + error));
        await Task.WhenAll(Enumerable.Range(0, 100).Select(i => Task.Run(() => store.Set("key" + i, i))));
        await store.FlushAsync();
        using var reloaded = new SettingsService(dir);
        for (int i = 0; i < 100; i++) Require(reloaded.Get("key" + i, -1) == i, "Missing setting " + i);
    });
    await Check("Corrupt settings recover from backup and preserve evidence", async () => {
        var dir = Dir("backup");
        using (var store = new SettingsService(dir)) {
            store.Set("value", 1); await store.FlushAsync();
            store.Set("value", 2); await store.FlushAsync();
        }
        File.WriteAllText(Path.Combine(dir, "settings.json"), "{broken");
        using var recovered = new SettingsService(dir);
        Require(recovered.Get("value", 0) == 1, "Backup was not used");
        Require(Directory.GetFiles(dir, "*.corrupt-*").Length == 1, "Corrupt evidence lost");
        recovered.Set("value", 3); await recovered.FlushAsync();
        Require(recovered.LastPersistenceError == null, "Recovery write failed");
    });
    await Check("Failed settings write preserves primary and can retry", async () => {
        var dir = Dir("locked");
        using var store = new SettingsService(dir, (message, error) => Console.WriteLine(message + ": " + error));
        store.Set("value", 1); await store.FlushAsync();
        using (var file = new FileStream(Path.Combine(dir, "settings.json"), FileMode.Open, FileAccess.Read, FileShare.Read)) {
            store.Set("value", 2); await store.FlushAsync();
            Require(store.LastPersistenceError != null, "Locked replacement unexpectedly succeeded");
            Require(File.ReadAllText(Path.Combine(dir, "settings.json")).Contains("1"), "Primary damaged");
        }
        await store.FlushAsync();
        Require(store.LastPersistenceError == null, "Retry failed");
        using var loaded = new SettingsService(dir);
        Require(loaded.Get("value", 0) == 2, "Retry lost dirty revision");
    });
    await Check("Throwing settings subscriber does not block later subscribers", async () => {
        using var store = new SettingsService(Dir("events"));
        var scope = new PluginScope("test");
        int errors = 0, delivered = 0;
        var scoped = new ScopedSettings(store, "test", scope, a => a(), a => { try { a(); } catch { errors++; } });
        scoped.Changed += _ => throw new Exception("plugin failure");
        scoped.Changed += _ => delivered++;
        scoped.Set("value", 1);
        Require(errors == 1 && delivered == 1, "Subscriber isolation failed");
        scope.Revoke(); scoped.Set("value", 2);
        Require(store.Get("test.value", 0) == 1, "Revoked settings changed host state");
        await store.FlushAsync();
    });
    await Check("Queued settings callback becomes silent after revoke", async () => {
        using var store = new SettingsService(Dir("queued"));
        var scope = new PluginScope("test");
        var pending = new Queue<Action>(); int delivered = 0;
        var scoped = new ScopedSettings(store, "test", scope, a => pending.Enqueue(a), a => a());
        scoped.Changed += _ => delivered++;
        scoped.Set("value", 1); scope.Revoke();
        while (pending.TryDequeue(out var callback)) callback();
        Require(delivered == 0, "Revoked queued callback ran");
        await store.FlushAsync();
    });
    await Check("Scope revocation cleans every resource despite disposal failure", () => {
        var scope = new PluginScope("test"); int disposed = 0, errors = 0;
        scope = new PluginScope("test", _ => errors++);
        scope.Register(new ActionDisposable(() => disposed++));
        scope.Register(new ActionDisposable(() => throw new Exception("dispose failure")));
        scope.Revoke(); scope.Revoke(); scope.Register(new ActionDisposable(() => disposed++));
        Require(disposed == 2 && errors == 1, "Scope cleanup failed");
        return Task.CompletedTask;
    });
    await Check("Install commit failure rolls old directory back", () => {
        var plugins = Dir("rollback"); var target = Path.Combine(plugins, "test-plugin");
        Installed(target, "1.0.0");
        var prepared = new PreparedInstall { TempDirectory = Path.Combine(plugins, "missing"), TargetDirectory = target, Manifest = Manifest("2.0.0") };
        try { LwpInstaller.Commit(prepared); throw new Exception("Expected commit failure"); }
        catch (DirectoryNotFoundException) { }
        Require(File.ReadAllText(Path.Combine(target, "Test.dll")) == "1.0.0", "Old version lost");
        return Task.CompletedTask;
    });
    await Check("Interrupted install restores old version; committed install keeps new", () => {
        var plugins = Dir("interrupted"); var retired = Path.Combine(plugins, ".rollback-test");
        Installed(retired, "1.0.0"); LwpInstaller.RecoverInterruptedInstalls(plugins);
        var target = Path.Combine(plugins, "test-plugin");
        Require(File.Exists(Path.Combine(target, "Test.dll")), "Interrupted old version not restored");
        Directory.Move(target, retired); Installed(target, "2.0.0");
        LwpInstaller.RecoverInterruptedInstalls(plugins);
        Require(File.ReadAllText(Path.Combine(target, "Test.dll")) == "2.0.0", "Committed new version overwritten");
        return Task.CompletedTask;
    });
    await Check("Package extraction rejects traversal", () => {
        var plugins = Dir("packages"); var package = Path.Combine(plugins, "bad.lwp");
        using (var archive = ZipFile.Open(package, ZipArchiveMode.Create)) {
            using (var writer = new StreamWriter(archive.CreateEntry("plugin.json").Open()))
                writer.Write("{\"id\":\"test-plugin\",\"name\":\"Test\",\"version\":\"1.0.0\",\"entry_dll\":\"Test.dll\",\"api_version\":2}");
            using var bad = new StreamWriter(archive.CreateEntry("../escaped.txt").Open()); bad.Write("bad");
        }
        try { LwpInstaller.Prepare(package, plugins); throw new Exception("Expected traversal rejection"); }
        catch (LwpInstallException) { }
        Require(!File.Exists(Path.Combine(root, "escaped.txt")), "Traversal escaped package directory");
        Require(Directory.GetDirectories(plugins, ".installing-*").Length == 0, "Failed package not cleaned");
        return Task.CompletedTask;
    });
    await Check("Queue tail follows owner and geometry remains fixed across pages", () => {
        Require(QueueLayoutPolicy.ResolveTailIndex(new[] { "pin1", "pin2", "other", "chosen" }, "chosen", 2, 3) == 3, "Owner lost");
        Require(QueueLayoutPolicy.ResolveTailIndex(new[] { "pin1", "pin2", "chosen", "other" }, "chosen", 3, 3) == 2, "Owner not followed");
        Require(QueueLayoutPolicy.ResolveTailIndex(new[] { "chosen", "pin2", "other" }, "chosen", 10, 3) == 2, "Pinned fallback wrong");
        Require(QueueLayoutPolicy.TotalHeight(152, 8, 3, 152, 8, 8, 28) == 668, "Queue footprint incorrect");
        Require(QueueLayoutPolicy.TotalHeight(152, 0, 3, 152, 8, 8, 28) == 152, "Empty queue spacing added");
        return Task.CompletedTask;
    });
    await Check("Tall hidden plugins cannot inflate queue or push its pager off screen", () => {
        var height = QueueLayoutPolicy.CardHeight(355, 760, 104, 8, 3, 8, 6, 28);
        Require(QueueLayoutPolicy.CardHeight(355, 760, 104, 1, 3, 8, 6, 28) == 240, "Wrong default limit");
        Require(QueueLayoutPolicy.CardHeight(355, 760, 104, 1, 3, 8, 6, 28, heightLimit: 310) == 310,
            "Custom limit ignored");
        Require(QueueLayoutPolicy.CardHeight(355, 760, 104, 8, 3, 8, 6, 28, heightLimit: 150) == 150,
            "Lower limit ignored");
        Require(height > 180 && height < 240, "Viewport should take precedence over the default cap");
        Require(QueueLayoutPolicy.TotalHeight(104, 8, 3, height, 8, 6, 28) <= 760, "Pager outside viewport");
        Require(QueueLayoutPolicy.CardHeight(355, 760, 104, 1, 3, 8, 6, 28, fitContent: true) == 355,
            "Single tall plugin was capped despite sufficient space");
        var fitted = QueueLayoutPolicy.CardHeight(355, 760, 104, 8, 3, 8, 6, 28, fitContent: true);
        Require(fitted > 180 && QueueLayoutPolicy.TotalHeight(104, 8, 3, fitted, 8, 6, 28) <= 760,
            "Fit mode should use available space without clipping the pager");
        var small = QueueLayoutPolicy.CardHeight(355, 440, 104, 8, 3, 8, 6, 28);
        Require(QueueLayoutPolicy.TotalHeight(104, 8, 3, small, 8, 6, 28) <= 440, "Small display overflow");
        Require(QueueLayoutPolicy.CardHeight(140, 760, 104, 8, 3, 8, 6, 28) == 140, "Normal plugin grew");
        return Task.CompletedTask;
    });
    await Check("High-DPI display adaptively lowers visible queue cards so cards stay unclipped", () => {
        // 2560x1600 @ 200% DPI: work area ~752 DIP, minus 2*Pad(48) and offset(6) => 698 DIP available.
        // Main island 150 DIP + 3 queue cards of 208 DIP (e.g. MediaDeck) cannot fit 3 cards at full height,
        // so adaptive policy drops visible queue cards from 3 to 2 (3 total on screen) and renders full 208 DIP.
        int visible200 = QueueLayoutPolicy.VisibleCards(208, 698, 150, 4, 3, 8, 6, 32);
        Require(visible200 == 2, $"Expected 2 visible queue cards on 2560x1600@200%, got {visible200}");
        double card200 = QueueLayoutPolicy.CardHeight(208, 698, 150, 4, visible200, 8, 6, 32);
        Require(card200 == 208, $"Expected full 208 DIP card height, got {card200}");
        Require(QueueLayoutPolicy.TotalHeight(150, 4, visible200, card200, 8, 6, 32) <= 698, "Adaptive 2-card stack overflowed");

        // When count == 3 and 3 cards don't fit at 208 DIP, dropping to visible == 2 must account for the pager button appearing.
        int visible3Items = QueueLayoutPolicy.VisibleCards(208, 698, 150, 3, 3, 8, 6, 32);
        Require(visible3Items == 2, $"Expected 3 queue items to adapt to 2 visible + pager, got {visible3Items}");
        Require(QueueLayoutPolicy.CardHeight(208, 698, 150, 3, visible3Items, 8, 6, 32) == 208, "Pager overhead clipped 2-card fallback");

        // Standard 148-150 DIP plugins still fit all 3 queue cards (4 total) on 2560x1600@200%.
        Require(QueueLayoutPolicy.VisibleCards(150, 698, 150, 5, 3, 8, 6, 32) == 3, "150 DIP cards should still fit 3 queue slots");

        // On larger desktop viewport (e.g. 1440p@125% => ~1050 DIP available), 208 DIP cards keep all 3 queue slots.
        Require(QueueLayoutPolicy.VisibleCards(208, 1050, 150, 5, 3, 8, 6, 32) == 3, "Large display should keep 3 visible queue cards");

        // Very tall unclipped card (355 DIP, fitContent: true) on 698 DIP viewport adapts down to 1 queue card at full 355 DIP.
        int visibleTall = QueueLayoutPolicy.VisibleCards(355, 698, 150, 4, 3, 8, 6, 32, fitContent: true);
        Require(visibleTall == 1, $"Expected 1 visible queue card for 355 DIP fitContent, got {visibleTall}");
        Require(QueueLayoutPolicy.CardHeight(355, 698, 150, 4, visibleTall, 8, 6, 32, fitContent: true) == 355, "355 DIP card was still clipped");

        // Fresh startup (_tailIndex = -1) with adaptive visible == 2 in single-card mode must show [0, 1], not skip index 1.
        var singleAdaptive = QueueLayoutPolicy.SelectVisibleIndices(new[] { "a", "b", "c", "d" },
            fullPage: false, owner: null, fallbackTail: -1, fallbackPage: 0, visible: 2);
        Require(singleAdaptive.SequenceEqual(new[] { 0, 1 }), "Adaptive single-card mode skipped second card");
        return Task.CompletedTask;
    });
    await Check("Full-page queue paging turns entire visible slices, keeps slot geometry stable, and remembers owner", () => {
        var six = new[] { "a", "b", "c", "d", "e", "f" };
        Require(QueueLayoutPolicy.PageCount(6, 3) == 2, "Wrong page count for 6/3");
        Require(QueueLayoutPolicy.SelectVisibleIndices(six, true, null, -1, 0, 3).SequenceEqual(new[] { 0, 1, 2 }),
            "Page 0 slice wrong");
        Require(QueueLayoutPolicy.SelectVisibleIndices(six, true, "f", -1, 1, 3).SequenceEqual(new[] { 3, 4, 5 }),
            "Page 1 slice wrong");

        // Partial last page (5 items, 3 visible) keeps 3 slots filled ([2, 3, 4]) so pager button & hit shape never jump.
        var five = new[] { "a", "b", "c", "d", "e" };
        Require(QueueLayoutPolicy.PageCount(5, 3) == 2, "Wrong page count for 5/3");
        Require(QueueLayoutPolicy.PageStart(5, 3, 1) == 2, "Partial last page should clamp start to count - visible");
        Require(QueueLayoutPolicy.SelectVisibleIndices(five, true, "e", -1, 1, 3).SequenceEqual(new[] { 2, 3, 4 }),
            "Clamped last page slice wrong");

        // Owner tracking across reorder/removal and adaptive visible == 2:
        var four = new[] { "a", "b", "c", "d" };
        Require(QueueLayoutPolicy.SelectVisibleIndices(four, true, "d", -1, 1, 2).SequenceEqual(new[] { 2, 3 }),
            "2-card full page did not follow owner");
        var withTempMsg = new[] { "(message)", "a", "b", "c", "d" };
        Require(QueueLayoutPolicy.SelectVisibleIndices(withTempMsg, true, null, -1, 0, 2).SequenceEqual(new[] { 0, 1 }),
            "Default page 0 must keep prepended temp message visible at slot 0");
        Require(QueueLayoutPolicy.SelectVisibleIndices(withTempMsg, true, "d", -1, 1, 2).SequenceEqual(new[] { 3, 4 }),
            "Paged owner was lost when temp message prepended");
        return Task.CompletedTask;
    });
    await Check("Queue indicator modes, dot steps, and smooth-scroll scrollbar metrics stay accurate", () => {
        // Default indicator mode must be None ("无"); page modes parse single / page / scroll cleanly.
        Require(QueueLayoutPolicy.ParseIndicatorMode(null) == QueueIndicatorMode.None, "Default indicator mode must be None");
        Require(QueueLayoutPolicy.ParseIndicatorMode("always") == QueueIndicatorMode.Always, "Always indicator mode not parsed");
        Require(QueueLayoutPolicy.ParseIndicatorMode("auto") == QueueIndicatorMode.Auto, "Auto indicator mode not parsed");
        Require(QueueLayoutPolicy.ParsePageMode(null) == QueuePageMode.Single, "Default page mode must be Single");
        Require(QueueLayoutPolicy.ParsePageMode("page") == QueuePageMode.Page, "Page mode not parsed");
        Require(QueueLayoutPolicy.ParsePageMode("scroll") == QueuePageMode.Scroll, "Scroll mode not parsed");

        var items = new[] { "a", "b", "c", "d", "e" };
        // Single-card rotation with 5 items & 3 visible has 3 tail states (indices 2, 3, 4).
        Require(QueueLayoutPolicy.ResolveIndicatorDots(items, QueuePageMode.Single, null, -1, 0, 3) == (3, 0),
            "Single-card default dot state wrong");
        Require(QueueLayoutPolicy.ResolveIndicatorDots(items, QueuePageMode.Single, "d", -1, 0, 3) == (3, 1),
            "Single-card active dot did not track owner");
        // Full-page mode with 5 items & 3 visible has 2 pages.
        Require(QueueLayoutPolicy.ResolveIndicatorDots(items, QueuePageMode.Page, null, -1, 0, 3) == (2, 0),
            "Full-page default dot state wrong");
        Require(QueueLayoutPolicy.ResolveIndicatorDots(items, QueuePageMode.Page, "e", -1, 1, 3) == (2, 1),
            "Full-page active dot did not track second page");
        // No overflow => 0 dots.
        Require(QueueLayoutPolicy.ResolveIndicatorDots(new[] { "a", "b" }, QueuePageMode.Single, null, -1, 0, 3) == (0, 0),
            "Non-overflow queue should report 0 indicator dots");

        // Smooth-scroll viewport, max offset, owner restoration, and scrollbar thumb proportion:
        double vp = QueueLayoutPolicy.ViewportHeight(5, 3, 150, 6);
        double total = QueueLayoutPolicy.ScrollContentHeight(5, 150, 6);
        double max = QueueLayoutPolicy.MaxScrollOffset(5, 3, 150, 6);
        Require(vp == 462 && total == 774 && max == 312, $"Unexpected scroll heights: vp={vp}, total={total}, max={max}");
        Require(QueueLayoutPolicy.ResolveLogicalScrollOffset(items, "d", -1, 3, 150, 6) == 156,
            "Remembered owner did not map to expected scroll offset");
        var (top0, h0) = QueueLayoutPolicy.ScrollbarThumb(vp, vp, total, 0, max);
        var (topEnd, hEnd) = QueueLayoutPolicy.ScrollbarThumb(vp, vp, total, max, max);
        Require(top0 == 0 && h0 > 200 && h0 < vp, "Scrollbar thumb size/start wrong");
        Require(Math.Abs(topEnd + hEnd - vp) < 1e-6, "Scrollbar thumb did not reach end of track");

        // Indicator placement prefers right side by default and falls back to left when right window or screen space is tight:
        Require(QueueLayoutPolicy.PlaceIndicatorRight(108, 948, 1056, 800, 1640, 0, 2560, 48),
            "Centered queue with sufficient right space must place indicator on right");
        Require(QueueLayoutPolicy.PlaceIndicatorRight(0, 840, 1056, 24, 864, 0, 2560, 48),
            "Left-aligned queue must place indicator on right");
        Require(!QueueLayoutPolicy.PlaceIndicatorRight(216, 1056, 1056, 1700, 2540, 0, 2560, 48),
            "Right-aligned queue lacking right canvas space must fall back to left");
        Require(!QueueLayoutPolicy.PlaceIndicatorRight(108, 948, 1056, 1700, 2540, 0, 2560, 48),
            "Queue dragged near right display edge must fall back to left despite window padding");

        // Reset-on-open home state across all 3 paging modes places highest-priority items (indices 0..visible-1) nearest the capsule:
        Require(QueueLayoutPolicy.SelectVisibleIndices(items, fullPage: false, owner: null, fallbackTail: -1, fallbackPage: 0, visible: 3)
            .SequenceEqual(new[] { 0, 1, 2 }), "Single-card reset did not start from highest-priority slice");
        Require(QueueLayoutPolicy.SelectVisibleIndices(items, fullPage: true, owner: null, fallbackTail: -1, fallbackPage: 0, visible: 3)
            .SequenceEqual(new[] { 0, 1, 2 }), "Full-page reset did not start from highest-priority page");
        Require(QueueLayoutPolicy.ResolveLogicalScrollOffset(items, anchorOwner: null, fallbackLogicalOffset: -1, visible: 3, cardHeight: 150, gap: 6) == 0,
            "Smooth-scroll reset did not return logical offset 0 (nearest capsule)");
        return Task.CompletedTask;
    });

    // ---- 2.6 增量能力的兼容性 ----

    await Check("An SDK-2.0-style surface implementation still compiles and keeps old semantics", () => {
        // 这个类只实现 2.0 时代的那 10 个成员：接口新增成员用的是默认实现，
        // 因此既有的第三方实现（以及它们的测试替身）不需要改一行代码就能继续工作。
        // 注意必须通过**接口**调用：默认实现只在接口引用上可见（C# 默认接口成员的规则）。
        IIslandSurface surface = new LegacySurface();
        surface.SetContent(new IslandLiveContent { Priority = 5 });
        Require(((LegacySurface)surface).ContentCallCount == 1, "Legacy SetContent broken");
        Require(((LegacySurface)surface).LastContent?.Priority == 5, "Legacy content lost");

        // 新成员走默认实现 → 转发到单实例那条；实例 id 本身被忽略（老宿主/替身认不出它）
        surface.SetContent("city-beijing", new IslandLiveContent { Priority = 9 });
        Require(((LegacySurface)surface).ContentCallCount == 2, "Default SetContent overload did not forward");
        Require(((LegacySurface)surface).LastContent?.Priority == 9, "Instance content lost");

        surface.RemoveContent("city-beijing");
        Require(((LegacySurface)surface).LastContent == null, "Default RemoveContent did not clear");
        return Task.CompletedTask;
    });

    await Check("Plugin bus delivers per topic and drops revoked subscriptions", () => {
        var bus = new PluginBus();
        var scope = new PluginScope("plugin-a");
        var subscriber = bus.For("plugin-a", scope);
        var publisher = bus.For("plugin-b", null);

        var received = new List<string>();
        subscriber.Subscribe("weather.changed", message =>
            received.Add(message.PublisherId + ":" + (string?)message.Payload));
        subscriber.Subscribe("other.topic", _ => received.Add("wrong topic"));

        publisher.Publish("weather.changed", "beijing");
        Require(received.Count == 1 && received[0] == "plugin-b:beijing", "Publish routing broken");

        // 停用插件：作用域撤销后，它的订阅必须再也收不到任何东西
        scope.Revoke();
        publisher.Publish("weather.changed", "shanghai");
        Require(received.Count == 1, "Revoked subscriber still received a message");
        return Task.CompletedTask;
    });

    await Check("Throwing subscriber cannot break the publisher or later subscribers", () => {
        var bus = new PluginBus();
        var first = bus.For("bad", new PluginScope("bad"));
        var second = bus.For("good", new PluginScope("good"));
        int delivered = 0;

        first.Subscribe("topic", _ => throw new Exception("subscriber failure"));
        second.Subscribe("topic", _ => delivered++);

        bus.For("publisher", null).Publish("topic", null);
        Require(delivered == 1, "Exception in one subscriber blocked another");
        return Task.CompletedTask;
    });

    await Check("Quiet mode expires and reports remaining time", async () => {
        using var store = new SettingsService(Dir("quiet"));
        Require(!QuietMode.IsActive(store), "Quiet active by default");

        QuietMode.Snooze(store, TimeSpan.FromMinutes(30));
        Require(QuietMode.IsActive(store), "Snooze did not take effect");
        Require(QuietMode.Remaining(store) > TimeSpan.FromMinutes(29), "Remaining time wrong");

        QuietMode.End(store);
        Require(!QuietMode.IsActive(store), "End did not clear snooze");
        Require(QuietMode.DescribeRemaining(store) == "未启用", "Ended snooze still described as active");

        // 已经过去的时间戳同样算"未启用"（不用删键）
        store.Set(QuietMode.UntilKey, DateTimeOffset.UnixEpoch.ToString("O"));
        Require(!QuietMode.IsActive(store), "Expired timestamp treated as active");
        await store.FlushAsync();
    });

    await Check("Message history keeps the newest entries and round-trips", async () => {
        var dir = Dir("history");
        var history = new MessageHistory(dir);
        for (int i = 0; i < MessageHistory.Capacity + 25; i++)
        {
            history.Add("title " + i, "text " + i, i % 2 == 0 ? "media" : null, null);
        }

        var recent = history.Recent;
        Require(recent.Count == MessageHistory.Capacity, "Capacity not enforced");
        Require(recent[0].Title == "title " + (MessageHistory.Capacity + 24), "Newest entry not first");

        history.Flush();
        var reloaded = new MessageHistory(dir);
        Require(reloaded.Recent.Count == MessageHistory.Capacity, "History did not persist");

        reloaded.Clear();
        Require(reloaded.Recent.Count == 0, "Clear failed");
        await Task.CompletedTask;
    });

    await Check("Startup guard escalates to safe mode after repeated unhealthy starts", () => {
        var dir = Dir("startup");
        // 模拟「启动后立刻崩溃」：每一次都不 Dispose、也不 MarkHealthy（Dispose 本身会标记健康）
        for (int i = 1; i <= StartupGuard.FailureThreshold; i++)
        {
            var guard = StartupGuard.Record(new MutedLogger(), dir);
            Require(guard.Attempt == i, "Attempt counter drifted at " + i);
            Require(guard.SafeModeRequested == (i >= StartupGuard.FailureThreshold),
                "Safe mode threshold wrong at attempt " + i);
        }

        // 一次健康启动（标记 + 正常退出）之后计数归零
        var healthy = StartupGuard.Record(new MutedLogger(), dir);
        Require(healthy.Attempt == StartupGuard.FailureThreshold + 1, "Attempt not incremented");
        healthy.Dispose();

        var next = StartupGuard.Record(new MutedLogger(), dir);
        Require(next.Attempt == 1, "Healthy start did not reset the counter");
        Require(!next.SafeModeRequested, "Safe mode stuck after healthy start");
        next.Dispose();
        return Task.CompletedTask;
    });

    await Check("Command line and URI parse to the same request", () => {
        var notify = CommandLine.Parse(new[] { "--notify", "构建完成", "耗时 1m20s" });
        Require(notify?.Kind == CommandKind.Notify, "Notify not parsed");
        Require(notify!.Title == "构建完成" && notify.Text == "耗时 1m20s", "Notify text wrong");

        var full = CommandLine.Parse(new[]
        {
            "--notify", "下载完成", "--glyph", "E896", "--accent", "#22C55E", "--duration", "6",
        });
        Require(full is not null, "Optional flags rejected the request");
        Require(full!.Glyph == "E896" && full.Accent == "#22C55E", "Optional flags lost");
        Require(full.DurationSeconds == 6, "Duration lost");

        var uri = CommandLine.Parse(new[] { "winisland://notify?title=%E6%9E%84%E5%BB%BA%E5%AE%8C%E6%88%90&text=1m20s" });
        Require(uri?.Kind == CommandKind.Notify, "URI not parsed");
        Require(uri!.Title == "构建完成" && uri.Text == "1m20s", "URI escaping broken");

        Require(CommandLine.Parse(new[] { "winisland://settings?page=plugins" })?.Page == "plugins", "Settings page lost");
        foreach (var input in new[] { "--hide", "winisland://hide" })
        {
            var hide = CommandLine.Parse(new[] { input });
            Require(hide != null && CommandLine.Deserialize(CommandLine.Serialize(hide))?.Kind == CommandKind.Hide,
                "Hide command lost during single-instance forwarding");
        }
        Require(CommandLine.Parse(new[] { "--quiet", "45" })?.QuietMinutes == 45, "Quiet minutes lost");
        Require(CommandLine.Parse(new[] { "--quiet" })?.QuietMinutes == 30, "Default quiet minutes wrong");
        Require(CommandLine.Parse(Array.Empty<string>()) == null, "Plain start treated as a command");
        Require(CommandLine.Parse(new[] { "--duration", "abc" }) == null, "Bogus flags became a command");

        // 同一份请求经过跨进程序列化之后必须等价
        var round = CommandLine.Deserialize(CommandLine.Serialize(full));
        Require(round?.Title == full.Title && round.DurationSeconds == full.DurationSeconds, "Serialize round-trip broke");
        return Task.CompletedTask;
    });

    await Check("Island content keys keep single-instance plugins byte-identical", () => {
        // 单实例：key 就是插件 id 本身（与 2.5 及以前完全相同）
        Require(IslandWindowKeys.LiveKey("media", null) == "media", "Single-instance key changed");
        Require(IslandWindowKeys.LiveKey("media", "") == "media", "Empty instance changed the key");

        // 多实例：带实例后缀，且绝不可能与单实例那条撞车
        Require(IslandWindowKeys.LiveKey("weather", "beijing") != "weather", "Instance key collided with plugin id");
        Require(IslandWindowKeys.LiveKey("weather", "beijing") != IslandWindowKeys.LiveKey("weather", "shanghai"),
            "Two instances share one key");

        // 插件 id 必须能从 key 里还原出来（宿主优先级设置键用插件 id，不能带实例后缀）
        Require(IslandWindowKeys.OwnerOfKey(IslandWindowKeys.LiveKey("weather", "beijing")) == "weather",
            "Owner not recoverable from instance key");
        Require(IslandWindowKeys.OwnerOfKey("media") == "media", "Plain owner broken");
        return Task.CompletedTask;
    });

    await Check("Monitor selection follows cursor, honours a pin, and never collapses to primary", () => {
        // 固定布局：主屏在右（1440x900 @0,0），副屏竖屏在左（1080x1920 @-1080,0）。
        // 这块逻辑曾经因为 DisplayArea.FindAll() 抛异常而全部退化到主屏 —— 多屏用户的岛
        // 永远赖在主屏，设置页也永远写「当前只检测到一块显示器」。
        var main = new MonitorInfo(@"\\.\DISPLAY1", true, 0, 0, 1440, 900, 0, 0, 1440, 860);
        var side = new MonitorInfo(@"\\.\DISPLAY2", false, -1080, 0, 1080, 1920, -1080, 0, 1080, 1880);
        var monitors = MonitorLayout.Sort(new[] { side, main });
        Require(monitors.Length == 2, "Both monitors must survive sorting");
        Require(monitors[0].Name == main.Name, "Primary must sort first");
        Require(monitors[1].Name == side.Name, "Secondary must follow, ordered by position");

        // 跟随鼠标：负坐标（副屏在左边）必须命中副屏，不能被夹成主屏
        Require(MonitorLayout.Pick(monitors, null, -500, 120, null)?.Name == side.Name,
            "Cursor on the left monitor must select it");
        Require(MonitorLayout.Pick(monitors, null, 700, 400, null)?.Name == main.Name,
            "Cursor on the primary must select it");

        // 指定显示器：即使鼠标在另一块屏上也必须听设置的
        Require(MonitorLayout.Pick(monitors, side.Name, 700, 400, null)?.Name == side.Name,
            "A pin must override the cursor");

        // 指定的屏被拔了：静默退回跟随鼠标，而不是死守主屏
        Require(MonitorLayout.Pick(monitors, @"\\.\DISPLAY9", -500, 120, null)?.Name == side.Name,
            "A stale pin must fall back to the cursor");

        // 用户手写的纯数字也认（\\.\DISPLAYn 的序号）
        Require(MonitorLayout.ByName(monitors, "2")?.Name == side.Name, "Numeric pin not matched");

        // 光标落在两屏之间的死区：取最近的一块，不能返回 null
        Require(MonitorLayout.Nearest(monitors, 2000, 100)?.Name == main.Name, "Dead zone must resolve to nearest");

        // 岛矩形跨在两屏交界处：按重叠面积取，面积大的那块赢
        Require(MonitorLayout.BestFit(monitors, -20, 50, 400, 200)?.Name == main.Name,
            "BestFit must pick the larger overlap");
        Require(MonitorLayout.BestFit(monitors, -1000, 50, 400, 200)?.Name == side.Name,
            "BestFit must pick the left monitor for a rect entirely on it");
        return Task.CompletedTask;
    });

    await Check("Island rules: parse, order, conditions, round-trip", () =>
    {
        const string json = """
        {
          // 注释与尾逗号都必须能读（规则源码允许随手写）
          "version": 1,
          "rules": [
            { "id": "game", "name": "游戏全屏", "when": { "process": "game*.exe", "fullscreen": true }, "then": { "mode": "hide" } },
            { "id": "browser", "name": "浏览器最大化", "when": { "process": "chrome.exe; msedge.exe", "maximized": true }, "then": { "mode": "strip" } },
            { "id": "night", "name": "深夜隐藏", "when": { "time": "22:00-07:00" }, "then": { "mode": "hide" } },
          ],
        }
        """;
        var (document, error) = IslandRules.Parse(json);
        Require(error == null, "rules parse failed: " + error);
        Require(document.Rules.Count == 3, "Expected 3 rules");
        Require(document.Rules[0].Id == "game", "Explicit ids must be preserved");
        Require(document.Rules[0].Then.Mode == RuleDisplayMode.Hide, "Mode must parse as enum");

        var noon = new DateTime(2026, 12, 7, 12, 0, 0);
        var context = new RuleContext("game.exe", @"C:\Games\game.exe", "Game", "UnityWndClass",
            true, false, false, false, noon);
        Require(IslandRules.Match(document.Rules, context)?.Id == "game", "Fullscreen game rule must match");

        context = context with { Process = "chrome.exe", ProcessPath = @"C:\Chrome\chrome.exe", Title = "标签页", Fullscreen = false, Maximized = true };
        Require(IslandRules.Match(document.Rules, context)?.Id == "browser", "Maximized browser rule must match");

        context = context with { Process = "notepad.exe", ProcessPath = @"C:\Windows\notepad.exe", Maximized = false, Now = new DateTime(2026, 12, 7, 23, 30, 0) };
        Require(IslandRules.Match(document.Rules, context)?.Id == "night", "Overnight time range must match");

        context = context with { Now = new DateTime(2026, 12, 7, 9, 0, 0) };
        Require(IslandRules.Match(document.Rules, context) == null, "Outside time range nothing may match");

        string serialized = IslandRules.Serialize(document);
        var (again, roundTripError) = IslandRules.Parse(serialized);
        Require(roundTripError == null && again.Rules.Count == 3, "Round-trip must keep every rule");
        Require(again.Rules[0].Then.Mode == RuleDisplayMode.Hide, "Round-trip must keep the mode");
        return Task.CompletedTask;
    });

    await Check("Island rules: wildcards, negation, regex title, disabled rules", () =>
    {
        var when = new RuleWhen
        {
            Process = "!explorer.exe; *",
            Title = "/^YouTube/",
            MediaPlaying = true,
            HasContent = false,
        };
        var rule = new IslandRule { Id = "x", Name = "x", When = when, Then = new RuleThen { Mode = RuleDisplayMode.Strip } };
        var documents = new List<IslandRule> { rule };
        var context = new RuleContext("chrome.exe", @"C:\Chrome\chrome.exe", "YouTube - 视频", "Chrome_WidgetWin_1",
            false, false, true, false, DateTime.Now);
        Require(IslandRules.Match(documents, context) != null, "Wildcard + regex + negation should match");

        Require(IslandRules.Match(documents, context with { Process = "explorer.exe" }) == null,
            "Negated process must veto the rule");
        Require(IslandRules.Match(documents, context with { Title = "首页" }) == null,
            "Regex title mismatch must veto the rule");
        Require(IslandRules.Match(documents, context with { MediaPlaying = false }) == null,
            "Media condition must veto the rule");
        Require(IslandRules.Match(documents, context with { HasContent = true }) == null,
            "Content condition must veto the rule");

        rule.Enabled = false;
        Require(IslandRules.Match(documents, context) == null, "Disabled rules must be skipped");
        return Task.CompletedTask;
    });

    await Check("Island rules: default mode and invalid source", () =>
    {
        Require(IslandRules.BaseMode(true, "hide", true, false) == RuleDisplayMode.Hide,
            "Fullscreen hide must beat idle strip");
        Require(IslandRules.BaseMode(false, "hide", true, false) == RuleDisplayMode.Strip,
            "Idle edge hide must strip when not fullscreen");
        Require(IslandRules.BaseMode(false, "strip", false, false) == RuleDisplayMode.Normal,
            "No avoidance setting must stay normal");
        Require(IslandRules.BaseMode(true, "normal", false, true) == RuleDisplayMode.Normal,
            "Normal fullscreen setting must stay visible");

        var (invalidDocument, invalidError) = IslandRules.Parse(
            """{ "rules": [ { "when": { "title": "/(/" }, "then": { "mode": "strip" } } ] }""");
        Require(invalidError != null && invalidError.Contains("正则"), "Broken regex must be rejected");
        Require(invalidDocument.Rules.Count == 0, "Rejected source must not yield half a rule set");

        var (badTimeDocument, badTimeError) = IslandRules.Parse(
            """{ "rules": [ { "when": { "time": "25:99-99:99" }, "then": { "mode": "strip" } } ] }""");
        Require(badTimeError != null && badTimeDocument.Rules.Count == 0, "Broken time range must be rejected");
        return Task.CompletedTask;
    });

    await Check("Taskbar embed policy: target taskbar DPI prevents cross-monitor doesNotFitStrip bounce", () =>
    {
        // 副屏 200% DPI（窗口尚未迁移，fallbackDpiScale=2.0）切回主屏 125% DPI（taskbarDpi=120，条带高 60px）：
        // 旧逻辑按 2.0 算出 (40+2)*2 = 84 > 60 误判装不下；新逻辑按目标任务栏自身 DPI 算出 52.5 <= 60。
        Require(TaskbarEmbedPolicy.StripFitsIsland(40, 2, taskbarDpi: 120, fallbackDpiScale: 2.0, islandScale: 1.0, stripHeightPx: 60),
            "125% primary taskbar must fit 40+2 DIP compact island even while HWND still carries 200% DPI");
        Require(!TaskbarEmbedPolicy.StripFitsIsland(40, 2, taskbarDpi: 120, fallbackDpiScale: 1.25, islandScale: 1.5, stripHeightPx: 60),
            "Oversized 150% island scale must not clip inside 60px taskbar strip");

        nint primaryTray = (nint)0x1033C;
        nint secondaryTray = (nint)0x10364;
        Require(TaskbarEmbedPolicy.DecideOcclusion(true, true, currentlyEmbedded: true, primaryTray, primaryTray)
                == EmbedOcclusionDecision.StayEmbeddedFrozen,
            "Already-embedded child on occluded taskbar must stay frozen without SetParent churn");
        Require(TaskbarEmbedPolicy.DecideOcclusion(true, true, currentlyEmbedded: false, nint.Zero, primaryTray)
                == EmbedOcclusionDecision.HideDetachedWithoutEmbedding,
            "Detached island when taskbar drops behind fullscreen must hide instead of calling SetParent on occluded tray");
        Require(TaskbarEmbedPolicy.DecideOcclusion(true, true, currentlyEmbedded: true, secondaryTray, primaryTray)
                == EmbedOcclusionDecision.HideDetachedWithoutEmbedding,
            "Cursor moving from secondary monitor onto fullscreen primary monitor must detach and hide without poking primary tray");
        Require(TaskbarEmbedPolicy.DecideOcclusion(true, false, currentlyEmbedded: false, nint.Zero, primaryTray)
                == EmbedOcclusionDecision.None,
            "Raised taskbar (Win pressed) must resume normal embedding");
        return Task.CompletedTask;
    });

    await Check("Fullscreen shell focus tracker: restores fullscreen app after Win menu or island card interaction", () =>
    {
        nint edge = (nint)0x2001;
        nint startMenu = (nint)0x3001;
        nint tray = (nint)0x1033C;
        nint otherApp = (nint)0x4001;

        ShellFocusObservation Obs(
            nint fg,
            ShellForegroundKind kind,
            long now,
            long lastClick = 0,
            bool mouseDown = false,
            bool overIsland = false,
            bool onStrip = false,
            bool settled = true,
            bool valid = true) => new(
            ForegroundHwnd: fg,
            Kind: kind,
            DisplayLeft: 0,
            DisplayTop: 0,
            DisplayRight: 2560,
            DisplayBottom: 1440,
            TrackedFullscreenStillValid: valid,
            NowTick: now,
            LastIslandPointerTick: lastClick,
            MouseButtonDown: mouseDown,
            CursorOverIsland: overIsland,
            CursorOnTaskbarStrip: onStrip,
            IslandSettledForRestore: settled);

        // 场景 1：仅悬停胶囊打开卡片列表（无点击），光标仍停在卡片上时直接按 Win 关闭开始菜单，焦点若掉到任务栏应立即收起并恢复 Edge
        var tracker = new FullscreenShellFocusTracker();
        Require(tracker.Observe(Obs(edge, ShellForegroundKind.FullscreenOnAnchorDisplay, 1000)).Kind == ShellFocusActionKind.None,
            "Fullscreen entry should only record handle");
        Require(tracker.Observe(Obs(startMenu, ShellForegroundKind.ShellFlyout, 1500)).Kind == ShellFocusActionKind.None,
            "Opening Start Menu should arm flyout state");
        var hoverWinClose = tracker.Observe(Obs(tray, ShellForegroundKind.Taskbar, 2200, lastClick: 0, mouseDown: false, overIsland: true, settled: false));
        Require(hoverWinClose.Kind == ShellFocusActionKind.CollapseAndRestoreFullscreen && hoverWinClose.TargetFullscreenHwnd == edge,
            "Pressing Win to close Start Menu while hovering expanded cards must collapse and restore fullscreen app");

        // 场景 2：按 Win 打开开始菜单 → 点击岛上卡片/翻页按钮触发 Light-Dismiss 到任务栏 → 交互期间保持在场，移回视频并落定后恢复 Edge
        tracker.Observe(Obs(edge, ShellForegroundKind.FullscreenOnAnchorDisplay, 3000));
        tracker.Observe(Obs(startMenu, ShellForegroundKind.ShellFlyout, 3200));
        tracker.NotifyIslandInteraction();
        var onCardClick = tracker.Observe(Obs(tray, ShellForegroundKind.Taskbar, 3300, lastClick: 3280, mouseDown: true, overIsland: true, settled: false));
        Require(onCardClick.Kind == ShellFocusActionKind.None && tracker.IsIslandDisrupted,
            "Clicking island card must keep taskbar/island open while user is interacting");
        Require(tracker.Observe(Obs(tray, ShellForegroundKind.Taskbar, 3600, lastClick: 3280, overIsland: false, onStrip: true, settled: true)).Kind == ShellFocusActionKind.None,
            "Moving along the taskbar strip must not hide taskbar under the cursor");
        var afterLeaveToVideo = tracker.Observe(Obs(tray, ShellForegroundKind.Taskbar, 3900, lastClick: 3280, overIsland: false, onStrip: false, settled: true));
        Require(afterLeaveToVideo.Kind == ShellFocusActionKind.RestoreFullscreenAfterIsland && afterLeaveToVideo.TargetFullscreenHwnd == edge,
            "Leaving island & taskbar back to fullscreen video must restore fullscreen foreground");

        // 场景 3：用户在岛外直接点击系统任务栏/托盘 → 尊重用户操作，不再抢回全屏
        tracker.Observe(Obs(edge, ShellForegroundKind.FullscreenOnAnchorDisplay, 5000));
        tracker.Observe(Obs(startMenu, ShellForegroundKind.ShellFlyout, 5100));
        Require(tracker.Observe(Obs(tray, ShellForegroundKind.Taskbar, 5300, lastClick: 0, mouseDown: true, overIsland: false)).Kind == ShellFocusActionKind.None,
            "Clicking external taskbar must not restore fullscreen");
        Require(!tracker.HasTrackedFullscreen, "External taskbar click must clear tracked fullscreen");

        // 场景 4：用户从开始菜单打开了其他普通应用 → 清空跟踪，绝不把全屏窗口顶回新应用之上
        tracker.Observe(Obs(edge, ShellForegroundKind.FullscreenOnAnchorDisplay, 6000));
        tracker.Observe(Obs(startMenu, ShellForegroundKind.ShellFlyout, 6100));
        Require(tracker.Observe(Obs(otherApp, ShellForegroundKind.OtherWindow, 6300)).Kind == ShellFocusActionKind.None
                && !tracker.HasTrackedFullscreen,
            "Switching to another normal app must clear fullscreen tracking");
        return Task.CompletedTask;
    });

    Console.WriteLine($"{passed} regression scenarios passed.");
}
finally { Directory.Delete(root, true); }

/// <summary>
/// 一个"2.0 时代写法"的 <see cref="IIslandSurface"/> 实现：只实现当年那 10 个成员。
/// 它能编译并通过上面的测试，就是"接口新增成员不会打断既有插件"的直接证据。
/// </summary>
internal sealed class LegacySurface : IIslandSurface
{
    public int ContentCallCount { get; private set; }
    public IslandLiveContent? LastContent { get; private set; }

    public void SetContent(IslandLiveContent? content)
    {
        ContentCallCount++;
        LastContent = content;
    }

    public void ShowMessage(IslandMessage message) { }
    public void Show(Microsoft.UI.Xaml.UIElement content, Windows.Foundation.Size size, TimeSpan? duration = null) { }
    public void DismissTemporary() { }
    public void AddSettingsPage(SettingsPageDescriptor page) { }
    public void RemoveSettingsPage(string pageId) { }
    public void AddDropTarget(IslandDropTarget target) { }
    public void RemoveDropTarget(string targetId) { }
    public void OpenSpotlight(IslandSpotlight spotlight) { }
    public void CloseSpotlight() { }
}

/// <summary>测试里不需要日志噪音。</summary>
internal sealed class MutedLogger : IPluginLogger
{
    public void Debug(string message) { }
    public void Info(string message) { }
    public void Warn(string message) { }
    public void Error(string message) { }
    public void Error(string message, Exception exception) { }
}
