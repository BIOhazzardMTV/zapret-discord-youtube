using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

internal static class InterfaceBindingTests
{
    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static string Indices(Adapter[] adapters)
    {
        return string.Join(",", adapters.Select(adapter => adapter.Index));
    }

    private static void TestSelection()
    {
        var path = Path.Combine(Path.GetTempPath(), "zapret-" + Guid.NewGuid() + ".json");
        var ethernet = new Adapter("Ethernet", 13, Guid.NewGuid());
        var wifi = new Adapter("Беспроводная сеть", 22, Guid.NewGuid());
        var vpn = new Adapter("VPN", 66, Guid.NewGuid());
        var renamedEthernet = new Adapter("Local network", 41, ethernet.Id);
        var reusedBinding = new Adapter(ethernet.Name, ethernet.Index, vpn.Id);
        Adapter[] available = { ethernet, wifi, vpn };
        using (var settings = new InterfaceSettings(path, () => available))
        {
            try
            {
                Expect(settings.Refresh() == null, "Missing settings should allow all interfaces");
                File.WriteAllText(path, "[{\"Name\":\"Ethernet\",\"Index\":13}]");
                available = new[] { new Adapter("Ethernet", 41, Guid.NewGuid()), new Adapter("VPN", 13, vpn.Id) };
                Expect(settings.Refresh().Length == 0, "Legacy migration requires both the saved name and index");
                available = new[] { ethernet, wifi, vpn };
                Expect(Indices(settings.Refresh()) == "13", "Migrate a matching legacy selection");
                Expect(settings.Read()[0].Id == ethernet.Id, "Persist the GUID during migration");
                available = new[] { renamedEthernet, reusedBinding };
                Expect(Indices(settings.Refresh()) == "41", "Use the migrated GUID after a rename and index change");

                available = new[] { ethernet, wifi, vpn };
                settings.Save(new[] { ethernet });
                Expect(Indices(settings.Refresh()) == "13", "Single selection");
                settings.Save(new[] { ethernet, wifi });
                Expect(Indices(settings.Refresh()) == "13,22", "Multiple selections");

                available = new[] { wifi, reusedBinding };
                Expect(Indices(settings.Refresh()) == "22", "Ignore a different GUID with the saved name and index");
                available = new[] { renamedEthernet, wifi, reusedBinding };
                Expect(Indices(settings.Refresh()) == "41,22", "Restore Ethernet at its new index and name");
                var saved = settings.Read()[0];
                Expect(saved.Id == ethernet.Id && saved.Name == "Local network" && saved.Index == 41,
                    "Persist the new name and index alongside the original GUID");

                available = new[] { vpn };
                Expect(settings.Refresh().Length == 0, "When every selection is absent, intercept nothing");
                settings.Save(new Adapter[0]);
                Expect(settings.Refresh() == null, "Explicitly disabling the restriction should allow all interfaces");
            }
            finally { File.Delete(path); }
        }
        Console.WriteLine("GUID selection, legacy migration and interface reassignment passed.");
    }

    private static int Main(string[] args)
    {
        ProcessJob.ContainChildren();
        TestSelection();
        TestWatcher(args[0], false);
        TestWatcher(args[0], true);
        TestLiveSettings(args[0], args[1], false);
        TestLiveSettings(args[0], args[1], true);
        return 0;
    }

    private static void TestLiveSettings(string engine, string serviceScript, bool service)
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "zapret live " + Guid.NewGuid())).FullName;
        var bin = Directory.CreateDirectory(Path.Combine(dir, "bin")).FullName;
        var utils = Directory.CreateDirectory(Path.Combine(dir, "utils")).FullName;
        string worker = Path.Combine(bin, "engine.exe");
        File.Copy(engine, worker);
        string fake = Path.Combine(bin, "ACTIVE_DISCORD_UDP.bin");
        File.WriteAllText(fake, "first");
        string game = Path.Combine(utils, "game_filter.enabled");
        string youtube = Path.Combine(utils, "youtube_ws.enabled");
        if (!service) File.Copy(serviceScript, Path.Combine(dir, "service.bat"));
        using (var stop = new ManualResetEvent(false))
        using (var settings = new InterfaceSettings(Path.Combine(utils, "interfaces.json"), () => new Adapter[0]))
        {
            string args = "\"--comment=original strategy\" \"--fixture=" + dir +
                "\" --lua-desync=fake:blob=ACTIVE_DISCORD --wf-tcp-out=443," +
                (service ? "12" : "ZAPRET_GAME_TCP") + " --wf-udp-out=443," + (service ? "12" : "ZAPRET_GAME_UDP");
            if (!service) args += " ZAPRET_YOUTUBE_WS_OPTIONS ZAPRET_YOUTUBE_WS_PROFILE";
            Exception failure = null;
            var watcher = new Thread(() =>
            {
                try { WinwsLauncher.Watch(settings, worker, args, true, service, stop, Console.WriteLine); }
                catch (Exception error) { failure = error; }
            });
            watcher.Start();
            try
            {
                int first = WaitForWorker(dir, 0);
                if (!service)
                {
                    string[] initial = File.ReadAllLines(Path.Combine(dir, "0-" + first + ".log"));
                    Expect(initial.Contains("--name=GooglevideoWS") && initial.Contains("--lua-init=@..\\lua\\wssize-retry.lua"),
                        "A running standalone strategy must start with the default YouTube WS profile");
                }
                var stamp = File.GetLastWriteTimeUtc(fake);
                string replacement = fake + ".tmp";
                File.WriteAllText(replacement, "other");
                File.SetLastWriteTimeUtc(replacement, stamp);
                File.Replace(replacement, fake, null);
                int reloaded = WaitForWorker(dir, 0, first);
                Expect(!IsRunning(first), "Replacing a fake must restart its worker even with the same file size and timestamp");
                Expect(File.ReadAllLines(Path.Combine(dir, "0-" + reloaded + ".log")).Contains("--wf-tcp-out=443,12"),
                    "Start with Game Filter disabled when its settings are absent");

                if (!service)
                {
                    File.WriteAllText(game, "mode=all\r\ntcp=4500-4501\r\nudp=6500-6501\r\n");
                    int updated = WaitForWorker(dir, 0, reloaded);
                    string[] arguments = File.ReadAllLines(Path.Combine(dir, "0-" + updated + ".log"));
                    Expect(!IsRunning(reloaded), "Stop the worker using the previous Game Filter ports");
                    Expect(arguments.Contains("--wf-tcp-out=443,4500-4501") && arguments.Contains("--wf-udp-out=443,6500-6501"),
                        "Apply the new TCP and UDP ranges to the running strategy");

                    File.WriteAllText(youtube, "mode=disabled");
                    int disabled = WaitForWorker(dir, 0, updated);
                    arguments = File.ReadAllLines(Path.Combine(dir, "0-" + disabled + ".log"));
                    Expect(!IsRunning(updated) && !arguments.Contains("--name=GooglevideoWS") &&
                        !arguments.Contains("--lua-init=@..\\lua\\wssize-retry.lua") && arguments.Contains("--wf-tcp-out=443,4500-4501"),
                        "Disable YouTube WS in the running strategy while keeping the active Game Filter");
                }
            }
            finally
            {
                stop.Set();
                watcher.Join();
                File.Delete(game);
                File.Delete(youtube);
                File.Delete(fake);
                File.Delete(worker);
                foreach (string file in Directory.GetFiles(dir)) File.Delete(file);
                Directory.Delete(utils);
                Directory.Delete(bin);
                Directory.Delete(dir);
                if (failure != null) throw new Exception("Watcher failed", failure);
            }
        }
    }

    private static int WaitForWorker(string directory, int index, int exclude = 0)
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            foreach (var file in Directory.GetFiles(directory, index + "-*.log"))
            {
                int pid = int.Parse(Path.GetFileNameWithoutExtension(file).Split('-')[1]);
                if (pid == exclude || !IsRunning(pid)) continue;
                string[] args = File.ReadAllLines(file);
                if (args.Length == 0) continue;
                if (index != 0)
                {
                    Expect(args[0] == "--wf-raw-filter=ifIdx=" + index,
                        "Binding should compose with the preset filter without restricting SubIfIdx.");
                    Expect(args.Contains("--wf-tcp-out=443"), "Keep the preset port filter");
                }
                Expect(args.Contains("--comment=original strategy"), "Preserve quoted preset arguments");
                return pid;
            }
            Thread.Sleep(100);
        }
        throw new Exception("No worker for interface " + index);
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using (var process = System.Diagnostics.Process.GetProcessById(pid)) return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
    }

    private static void TestWatcher(string engine, bool service)
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "zapret watch " + Guid.NewGuid())).FullName;
        var ethernet = new Adapter("Ethernet", 13, Guid.NewGuid());
        var wifi = new Adapter("Wi-Fi", 22, Guid.NewGuid());
        var reusedBinding = new Adapter(ethernet.Name, ethernet.Index, Guid.NewGuid());
        Adapter[] available = { ethernet, wifi };
        using (var stop = new ManualResetEvent(false))
        using (var settings = new InterfaceSettings(Path.Combine(dir, "interfaces.json"), () => Volatile.Read(ref available)))
        {
            Exception failure = null;
            var watcher = new Thread(() =>
            {
                try
                {
                    string args = "--wf-tcp-out=443 \"--comment=original strategy\" \"--fixture=" + dir + "\"";
                    WinwsLauncher.Watch(settings, engine, args, true, service, stop, Console.WriteLine);
                }
                catch (Exception error) { failure = error; }
            });
            watcher.Start();
            try
            {
                int unrestricted = WaitForWorker(dir, 0);
                settings.Save(new[] { ethernet });
                int originalEthernet = WaitForWorker(dir, 13);
                Expect(!IsRunning(unrestricted), "Stop the unrestricted worker before starting a restricted worker");
                Volatile.Write(ref available, new[] { new Adapter("Local network", 13, ethernet.Id), wifi });
                settings.Save(new[] { ethernet, wifi });
                int originalWifi = WaitForWorker(dir, 22);
                Expect(IsRunning(originalEthernet), "Renaming Ethernet at the same index keeps its worker");

                Volatile.Write(ref available, new[] { new Adapter("Local network", 41, ethernet.Id), wifi, reusedBinding });
                int replacement = WaitForWorker(dir, 41);
                Expect(!IsRunning(originalEthernet), "Stop the worker for the index now assigned to a different GUID");
                Expect(IsRunning(originalWifi), "Keep the unaffected Wi-Fi worker");
                Expect(settings.Read()[0].Index == 41, "Persist the replacement index");

                Volatile.Write(ref available, new[] { reusedBinding });
                for (int attempt = 0; attempt < 50 && (IsRunning(replacement) || IsRunning(originalWifi)); attempt++)
                    Thread.Sleep(100);
                Expect(!IsRunning(replacement) && !IsRunning(originalWifi), "Stop capture when all selections disappear");
                Expect(Directory.GetFiles(dir, "0-*.log").Length == 1, "Do not fall back to unrestricted capture");
                Expect(Directory.GetFiles(dir, "13-*.log").Length == 1, "Do not start a worker for the reused name and index");

                Volatile.Write(ref available, new[] { wifi });
                int returnedWifi = WaitForWorker(dir, 22, originalWifi);
                stop.Set();
                watcher.Join();
                Expect(!IsRunning(returnedWifi), "Stopping the watcher must stop the remaining worker");
            }
            finally
            {
                stop.Set();
                watcher.Join();
                foreach (string file in Directory.GetFiles(dir)) File.Delete(file);
                Directory.Delete(dir);
                if (failure != null) throw new Exception("Watcher failed", failure);
            }
        }
        Console.WriteLine(service ? "Service-mode watcher passed." : "Manual-mode watcher passed.");
    }
}

internal static class FakeWinws
{
    private static void Main(string[] args)
    {
        string dir = args.Single(arg => arg.StartsWith("--fixture=")).Substring("--fixture=".Length);
        var binding = Regex.Match(args[0], @"^--wf-raw-filter=ifIdx=(\d+)$");
        string index = binding.Success ? binding.Groups[1].Value : "0";
        int pid = System.Diagnostics.Process.GetCurrentProcess().Id;
        File.WriteAllLines(Path.Combine(dir, index + "-" + pid + ".log"), args);
        Thread.Sleep(Timeout.Infinite);
    }
}
