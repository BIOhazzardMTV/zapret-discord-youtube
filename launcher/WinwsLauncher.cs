using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.Serialization;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

internal sealed class WinwsLauncher : ServiceBase
{
    private const string ServiceFlag = "--zapret-service";
    private const string SettingsFlag = "--zapret-interfaces";
    private const string GameTcp = "ZAPRET_GAME_TCP";
    private const string GameUdp = "ZAPRET_GAME_UDP";
    private const string YoutubeOptions = "ZAPRET_YOUTUBE_WS_OPTIONS";
    private const string YoutubeProfile = "ZAPRET_YOUTUBE_WS_PROFILE";
    private static readonly Regex GamePorts = new Regex(@"(?<=[=,])(" + GameTcp + "|" + GameUdp + @")(?=[,\s]|$)");
    private static readonly string Bin = AppDomain.CurrentDomain.BaseDirectory;
    private readonly string arguments;
    private readonly bool supportsBinding;
    private readonly ManualResetEvent stopping = new ManualResetEvent(false);
    private Thread watcher;

    private WinwsLauncher(string arguments, bool supportsBinding)
    {
        this.arguments = arguments;
        this.supportsBinding = supportsBinding;
        ServiceName = "zapret";
        CanShutdown = true;
    }

    private static int Main(string[] args)
    {
        try
        {
            if (args.Length == 1 && args[0] == SettingsFlag)
            {
                Console.OutputEncoding = Encoding.UTF8;
                using (var settings = OpenSettings()) settings.Configure();
                return 0;
            }

            // Forward the original quoting to the Cygwin engine.
            string arguments = AfterFirstArgument(Environment.CommandLine);
            bool service = args.Length > 0 && args[0] == ServiceFlag;
            if (service)
            {
                arguments = AfterFirstArgument(arguments);
                args = args.Skip(1).ToArray();
            }
            bool supportsBinding = args.Length > 0 && !args[0].StartsWith("@") && !args[0].StartsWith("$") &&
                !args.Any(OverridesFilter);

            using (var launcher = new WinwsLauncher(arguments, supportsBinding))
            {
                // Session 0 also covers services installed before the explicit service flag was added.
                if (service || Process.GetCurrentProcess().SessionId == 0)
                {
                    ServiceBase.Run(launcher);
                    return launcher.ExitCode;
                }

                Console.CancelKeyPress += (sender, e) => { e.Cancel = true; launcher.stopping.Set(); };
                return launcher.Run(false, Console.Error.WriteLine);
            }
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("zapret: " + error.Message);
            return 1;
        }
    }

    private static string AfterFirstArgument(string commandLine)
    {
        return Regex.Replace(commandLine, "^\\s*(?:\"[^\"]*\"|[^\\s]+)\\s*", "");
    }

    private static bool OverridesFilter(string argument)
    {
        string option = argument.Split('=')[0].TrimStart('-');
        if (!option.StartsWith("wf-", StringComparison.Ordinal)) return false;
        // getopt_long_only also accepts unambiguous prefixes of these options.
        return option == "wf-raw" || "wf-raw-filter".StartsWith(option, StringComparison.Ordinal) ||
            "wf-iface".StartsWith(option, StringComparison.Ordinal) ||
            "wf-save".StartsWith(option, StringComparison.Ordinal);
    }

    private static InterfaceSettings OpenSettings()
    {
        return new InterfaceSettings(Path.Combine(Bin, "..", "utils", "network_interfaces.json"),
            InterfaceSettings.Enumerate);
    }

    private int Run(bool service, Action<string> log)
    {
        ProcessJob.ContainChildren();
        using (var settings = OpenSettings())
            return Watch(settings, Path.Combine(Bin, "winws2.exe"), arguments, supportsBinding, service, stopping, log);
    }

    internal static int Watch(InterfaceSettings settings, string engine, string arguments, bool supportsBinding,
        bool service, WaitHandle stopping, Action<string> log)
    {
        Process running = null;
        Adapter[] activeBindings = null;
        string activeBindingNames = null;
        bool failed = false;
        string bin = Path.GetDirectoryName(engine);
        var fakePaths = new[] { "ACTIVE_DISCORD", "ACTIVE_GAME" }
            .Where(name => Regex.IsMatch(arguments, @"\b" + name + @"(?:_UDP\.bin)?\b",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            .Select(name => Path.Combine(bin, name + "_UDP.bin")).ToArray();
        bool liveGameFilter = !service && GamePorts.IsMatch(arguments);
        string gameFilterPath = Path.Combine(bin, "..", "utils", "game_filter.enabled");
        bool liveYoutube = arguments.Contains(YoutubeOptions) || arguments.Contains(YoutubeProfile);
        string youtubePath = Path.Combine(bin, "..", "utils", "youtube_ws.enabled");
        byte[] youtubeSettings = null;
        string[] youtubeArguments = null;
        string activeArguments = null;
        byte[][] activeFakes = null;
        string refreshError = null;
        string lastError = null;
        try
        {
            while (!stopping.WaitOne(0))
            {
                bool reload = false;
                try
                {
                    string nextArguments = liveGameFilter ? ApplyGameFilter(arguments, gameFilterPath) : arguments;
                    if (liveYoutube)
                    {
                        byte[] nextYoutubeSettings = ReadWatchedFile(youtubePath);
                        if (youtubeSettings == null || !nextYoutubeSettings.SequenceEqual(youtubeSettings))
                        {
                            youtubeArguments = ReadYoutubeArguments(Path.GetDirectoryName(bin));
                            youtubeSettings = nextYoutubeSettings;
                        }
                        nextArguments = nextArguments.Replace(YoutubeOptions, youtubeArguments[0])
                            .Replace(YoutubeProfile, youtubeArguments[1]);
                    }
                    var nextFakes = fakePaths.Select(ReadWatchedFile).ToArray();
                    bool argumentsChanged = activeArguments != nextArguments;
                    reload = activeArguments != null && (argumentsChanged ||
                        nextFakes.Where((bytes, index) => !bytes.SequenceEqual(activeFakes[index])).Any());
                    activeArguments = nextArguments;
                    activeFakes = nextFakes;
                    refreshError = null;
                }
                catch (Exception error)
                {
                    if (!(error is IOException || error is UnauthorizedAccessException || error is Win32Exception)) throw;
                    if (error.Message != refreshError) log(error.Message);
                    refreshError = error.Message;
                }

                Adapter[] selected;
                try
                {
                    selected = settings.Refresh();
                    lastError = null;
                }
                catch (Exception error)
                {
                    if (!(error is IOException || error is UnauthorizedAccessException ||
                        error is SerializationException || error is InvalidDataException ||
                        error is NetworkInformationException)) throw;
                    selected = new Adapter[0];
                    if (error.Message != lastError) log(error.Message);
                    lastError = error.Message;
                }

                if (selected != null)
                {
                    if (!supportsBinding)
                        throw new InvalidOperationException("Interface binding requires explicit preset arguments without a custom interface or raw filter.");
                    Array.Sort(selected, (left, right) => left.Index.CompareTo(right.Index));
                }

                if (running != null)
                {
                    bool bindingsChanged = selected == null || activeBindings == null
                        ? selected != activeBindings
                        : selected.Length != activeBindings.Length || selected.Where((adapter, index) =>
                            adapter.Index != activeBindings[index].Index || adapter.Id != activeBindings[index].Id).Any();
                    if (reload || bindingsChanged)
                    {
                        if (activeBindingNames != null) log("Released " + activeBindingNames + ".");
                        failed = false;
                    }
                    else
                    {
                        if (!running.HasExited)
                        {
                            failed = false;
                            stopping.WaitOne(1000);
                            continue;
                        }
                        if (activeBindings == null) return running.ExitCode;
                        if (!failed)
                            log(string.Format("winws exited for {0} with code {1}. Retrying.",
                                activeBindingNames, running.ExitCode));
                        failed = true;
                    }
                    var process = running;
                    running = null;
                    StopProcess(process);
                }

                if (activeArguments != null && (selected == null || selected.Length > 0) && !stopping.WaitOne(0))
                {
                    string filter = selected == null ? "" : "--wf-raw-filter=\"" + string.Join(" or ",
                        selected.Select(adapter => "ifIdx=" + adapter.Index.ToString(CultureInfo.InvariantCulture))) + "\" ";
                    running = StartEngine(engine, filter + activeArguments, service);
                    activeBindings = selected;
                    activeBindingNames = selected == null ? null : string.Join(", ",
                        selected.Select(adapter => string.Format("{0} ({1})", adapter.Name, adapter.Index)));
                    if (activeBindingNames != null && !failed)
                        log("Started winws for " + activeBindingNames + ".");
                }
                stopping.WaitOne(1000);
            }
            return 0;
        }
        finally
        {
            if (running != null) StopProcess(running);
        }
    }

    private static string[] ReadYoutubeArguments(string root)
    {
        const string optionsKey = "options=";
        const string profileKey = "profile=";
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            "/d /v:off /c \"\"" + Path.Combine(root, "service.bat") + "\" youtube_ws_args\"")
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        };
        var process = Process.Start(info);
        try
        {
            if (!process.WaitForExit(5000) || process.ExitCode != 0)
                throw new IOException("Could not read the YouTube WS settings.");
            string options = process.StandardOutput.ReadLine();
            string profile = process.StandardOutput.ReadLine();
            if (options == null || !options.StartsWith(optionsKey, StringComparison.Ordinal) ||
                profile == null || !profile.StartsWith(profileKey, StringComparison.Ordinal))
                throw new IOException("Invalid YouTube WS arguments from service.bat.");
            return new[] { options.Substring(optionsKey.Length), profile.Substring(profileKey.Length) };
        }
        finally { StopProcess(process); }
    }

    private static byte[] ReadWatchedFile(string path)
    {
        try
        {
            using (var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var contents = new MemoryStream())
            {
                stream.CopyTo(contents);
                return contents.ToArray();
            }
        }
        catch (FileNotFoundException) { return new byte[0]; }
        catch (DirectoryNotFoundException) { return new byte[0]; }
    }

    private static string ApplyGameFilter(string arguments, string path)
    {
        string mode = "disabled", tcp = "", udp = "";
        using (var reader = new StringReader(Encoding.UTF8.GetString(ReadWatchedFile(path)).TrimStart('\uFEFF')))
        {
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                var entry = line.Split(new[] { '=' }, 2);
                string value = entry.Length == 2 ? entry[1] : "";
                switch (entry[0].ToLowerInvariant())
                {
                    case "mode": if (value.Length > 0) mode = value.ToLowerInvariant(); break;
                    case "all": mode = "all"; break;
                    case "tcp": if (value.Length == 0) mode = "tcp"; else tcp = value; break;
                    case "udp": if (value.Length == 0) mode = "udp"; else udp = value; break;
                }
            }
        }
        string tcpPorts = mode == "all" || mode == "tcp" ? GamePortRange(tcp) : "12";
        string udpPorts = mode == "all" || mode == "udp" ? GamePortRange(udp) : "12";
        return GamePorts.Replace(arguments, match => match.Value == GameTcp ? tcpPorts : udpPorts);
    }

    private static string GamePortRange(string input)
    {
        string range = input.Replace(" ", "");
        foreach (string item in range.Split(','))
        {
            var match = Regex.Match(item, @"\A([1-9][0-9]{0,4})(?:-([1-9][0-9]{0,4}))?\z");
            if (!match.Success) return "1024-65535";
            int first = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            int last = match.Groups[2].Success ? int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) : first;
            if (first > last || last > 65535) return "1024-65535";
        }
        return range;
    }

    private static Process StartEngine(string engine, string arguments, bool service)
    {
        return Process.Start(new ProcessStartInfo(engine, arguments)
        {
            WorkingDirectory = Path.GetDirectoryName(engine),
            UseShellExecute = false,
            CreateNoWindow = service
        });
    }

    private static void StopProcess(Process process)
    {
        using (process)
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { if (!process.HasExited) throw; }
            catch (Win32Exception) { if (!process.HasExited) throw; }
            if (!process.WaitForExit(5000))
                throw new System.TimeoutException("Could not stop winws before applying updated settings.");
        }
    }

    protected override void OnStart(string[] args)
    {
        watcher = new Thread(() =>
        {
            int code = 1;
            try { code = Run(true, LogService); }
            catch (Exception error) { LogService(error.Message); }
            if (!stopping.WaitOne(0))
            {
                LogService("winws stopped unexpectedly. Exit code: " + code);
                Environment.Exit(code == 0 ? 1 : code);
            }
        });
        watcher.Start();
    }

    private void LogService(string message)
    {
        try { EventLog.WriteEntry(message); }
        catch (Win32Exception) { }
        catch (InvalidOperationException) { }
        catch (System.Security.SecurityException) { }
    }

    protected override void OnStop()
    {
        stopping.Set();
        watcher.Join();
    }

    protected override void OnShutdown()
    {
        OnStop();
    }
}
