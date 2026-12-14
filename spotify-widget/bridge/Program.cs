using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;

namespace SpotifyBridge
{
    /// <summary>
    /// SpotifyBridge.exe                 runs in the background: pushes Spotify's state to PhoneBox and takes commands
    /// SpotifyBridge.exe play-pause      sends one command to the running bridge (starts it first if needed)
    ///
    /// Commands: play-pause, next, prev, shuffle, repeat, like, mute, volume &lt;0-100&gt;, volume-up, volume-down, stop.
    /// Options:  --port &lt;n&gt; (PhoneBox's local port, default 8765), --key &lt;name&gt; (the push key, default spotify-app).
    /// </summary>
    internal static class Program
    {
        private const string PipeName = "PhoneBoxSpotifyBridge";
        private const string MutexName = "Local\\PhoneBoxSpotifyBridge";

        private static int _port = 8765;
        private static string _key = "spotify-app";

        [MTAThread]
        private static int Main(string[] args)
        {
            var command = new StringBuilder();
            for (var i = 0; i < args.Length; i++)
            {
                if (args[i] == "--port" && i + 1 < args.Length && int.TryParse(args[++i], out var p) && p > 0 && p < 65536) _port = p;
                else if (args[i] == "--key" && i + 1 < args.Length) _key = args[++i];
                else if (args[i] != "--serve") command.Append(command.Length > 0 ? " " : "").Append(args[i]);
            }
            if (command.ToString() == "diag") return Diag();
            if (command.ToString().StartsWith("diag-volume ")) return DiagVolume(int.Parse(command.ToString().Substring(12)));
            return command.Length == 0 ? Serve() : Send(command.ToString());
        }

        /// <summary>Sets the volume in this process and prints what Spotify reports meanwhile.</summary>
        private static int DiagVolume(int target)
        {
            var ui = new SpotifyUi();
            var sw = Stopwatch.StartNew();
            Console.WriteLine("t=0 volume=" + ui.Read().Volume + " target=" + target);
            var error = ui.SetVolume(target);
            Console.WriteLine("t=" + sw.ElapsedMilliseconds + " SetVolume -> " + (error ?? "ok") + " | " + ui.LastVolumeLog);
            for (var i = 0; i < 8; i++) { Thread.Sleep(150); Console.WriteLine("t=" + sw.ElapsedMilliseconds + " volume=" + ui.Read().Volume); }
            return 0;
        }

        /// <summary>What the bridge sees, written to standard output (run with its output redirected to a file).</summary>
        private static int Diag()
        {
            var media = new SpotifyMedia();
            Console.WriteLine("Media sessions: " + media.Sessions());
            var info = media.Read(new SpotifyUi().Read().Duration);
            Console.WriteLine(info == null
                ? "Spotify session: none" + (media.LastError == null ? "" : " (" + media.LastError + ")")
                : "Spotify session: '" + info.Title + "' by '" + info.Artist + "', playing=" + info.Playing + ", cover=" + (info.Cover?.Length ?? 0) + " chars, timeline=" + info.Position + "/" + info.Duration);
            var ui = new SpotifyUi().Read();
            Console.WriteLine("Player bar: found=" + ui.Found + ", minimized=" + ui.Minimized + ", volume=" + ui.Volume + ", shuffle=" + ui.Shuffle
                + ", repeat=" + ui.Repeat + ", liked=" + ui.Liked + ", position=" + ui.Position + "/" + ui.Duration);
            return 0;
        }

        // ------------------------------------------------------------------ client: one command

        private static int Send(string command)
        {
            var answer = TrySend(command);
            if (answer == null && command != "stop")
            {
                // not running yet: start the bridge, then hand the command over
                var self = Process.GetCurrentProcess().MainModule.FileName;
                Process.Start(new ProcessStartInfo(self, "--serve --port " + _port + " --key " + _key) { UseShellExecute = false, CreateNoWindow = true });
                for (var i = 0; i < 40 && answer == null; i++) { Thread.Sleep(100); answer = TrySend(command); }
            }
            return answer == "ok" || (answer == null && command == "stop") ? 0 : 1;
        }

        private static string TrySend(string command)
        {
            try
            {
                using (var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut))
                {
                    pipe.Connect(300);
                    var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
                    var reader = new StreamReader(pipe, Encoding.UTF8);
                    writer.WriteLine(command);
                    return reader.ReadLine() ?? "error";
                }
            }
            catch { return null; }
        }

        // ------------------------------------------------------------------ server: the background bridge

        private static readonly object Gate = new object();
        private static readonly AutoResetEvent Wake = new AutoResetEvent(false);
        private static readonly SpotifyUi Ui = new SpotifyUi();
        private static readonly SpotifyMedia Media = new SpotifyMedia();
        private static volatile bool _stopping;
        private static string _note;

        private static int Serve()
        {
            using (var single = new Mutex(true, MutexName, out var first))
            {
                if (!first) return 0;
                new Thread(PipeLoop) { IsBackground = true, Name = "pipe" }.Start();
                new Thread(VolumeLoop) { IsBackground = true, Name = "volume" }.Start();
                Loop();
                Push(null);
                return 0;
            }
        }

        private static void PipeLoop()
        {
            // only this Windows account may send commands
            var security = new PipeSecurity();
            security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User, PipeAccessRights.FullControl, AccessControlType.Allow));
            while (!_stopping)
            {
                try
                {
                    using (var pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.None, 1024, 1024, security))
                    {
                        pipe.WaitForConnection();
                        var reader = new StreamReader(pipe, Encoding.UTF8);
                        var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
                        var line = (reader.ReadLine() ?? "").Trim();
                        string error;
                        lock (Gate) error = Run(line);
                        _note = error;
                        writer.WriteLine(error == null ? "ok" : "error " + error);
                        Wake.Set();
                    }
                }
                catch (IOException) { }
                catch (Exception) { Thread.Sleep(500); }
            }
        }

        private static string Run(string line)
        {
            var parts = line.Split(new[] { ' ' }, 2, StringSplitOptions.RemoveEmptyEntries);
            var name = parts.Length > 0 ? parts[0].ToLowerInvariant() : "";
            var arg = parts.Length > 1 ? parts[1] : "";
            switch (name)
            {
                case "stop": _stopping = true; return null;
                case "play-pause":
                case "next":
                case "prev":
                    // Windows' media session works also while Spotify is minimized; the player bar is the fallback
                    var media = Media.Act(name);
                    return media == null ? null : Ui.Click(name);
                case "shuffle":
                case "repeat":
                case "like":
                case "mute":
                    return Ui.Click(name);
                case "volume":
                    if (!double.TryParse(arg, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) return "volume needs a number from 0 to 100";
                    return AimVolume((int)Math.Round(v));
                case "volume-up":
                case "volume-down":
                    // from where the volume is headed, so quick taps add up
                    var from = _volumeTarget >= 0 ? _volumeTarget : Ui.CurrentVolume() ?? -1;
                    return from < 0 ? "Spotify is not running" : AimVolume(from + (name == "volume-up" ? 10 : -10));
                default: return "unknown command: " + name;
            }
        }

        // ------------------------------------------------------------------ volume: a thread that heads for the newest target

        private static volatile int _volumeTarget = -1;
        private static readonly AutoResetEvent VolumeWake = new AutoResetEvent(false);

        /// <summary>Takes a target and answers at once; a slider dragged on the phone sends several, and only the newest counts.</summary>
        private static string AimVolume(int target)
        {
            if (Ui.Minimized) return "Spotify is minimized";
            _volumeTarget = Math.Max(0, Math.Min(100, target));
            VolumeWake.Set();
            return null;
        }

        private static void VolumeLoop()
        {
            while (!_stopping)
            {
                VolumeWake.WaitOne(1000);
                var misses = 0;
                while (!_stopping && _volumeTarget >= 0)
                {
                    var target = _volumeTarget;
                    SpotifyUi.Step step;
                    lock (Gate) step = Ui.StepVolume(target, out _);
                    if (step == SpotifyUi.Step.Moved) { misses = 0; Wake.Set(); continue; }
                    if (step == SpotifyUi.Step.Missed && ++misses <= 12) continue;
                    // reached, or Spotify is gone / minimized / won't take keys: stop unless a newer target came meanwhile
                    if (target == _volumeTarget) _volumeTarget = -1;
                    Wake.Set();
                }
            }
        }

        private static void Loop()
        {
            string lastSignature = null;
            double lastPosition = 0;
            bool lastPlaying = false;
            var lastPush = DateTime.MinValue;
            while (!_stopping)
            {
                try
                {
                    SpotifyUi.Snapshot ui;
                    SpotifyMedia.Info media;
                    lock (Gate) { ui = Ui.Read(); media = Media.Read(ui.Duration); }
                    var now = DateTime.UtcNow;
                    // Windows' media session keeps counting while Spotify is minimized; the player bar then stands still
                    var position = media?.Position ?? ui.Position ?? 0;
                    var playing = media?.Playing ?? false;
                    var json = State(ui, media, position, now);
                    var signature = Signature(ui, media);
                    // the phone counts the position on by itself: a push only for a change, a jump (seek) or now and then
                    var expected = lastPosition + (lastPlaying ? (now - lastPush).TotalSeconds : 0);
                    var jumped = Math.Abs(position - expected) > 3;
                    if (signature != lastSignature || jumped || (now - lastPush).TotalSeconds >= 20)
                    {
                        if (Push(json)) { lastSignature = signature; lastPosition = position; lastPlaying = playing; lastPush = now; }
                    }
                }
                catch { }
                Wake.WaitOne(1000);
            }
        }

        private static string Signature(SpotifyUi.Snapshot ui, SpotifyMedia.Info media) => string.Join("|",
            ui.Found, ui.Minimized, ui.Shuffle, ui.Repeat, ui.Liked, ui.Volume, ui.Duration,
            media?.Title, media?.Artist, media?.Playing, media?.OtherPlaying, media?.Cover?.Length, _note);

        private static string State(SpotifyUi.Snapshot ui, SpotifyMedia.Info media, double position, DateTime now)
        {
            var j = new Json();
            j.Begin();
            j.Bool("running", ui.Found || media != null);
            j.Bool("minimized", ui.Minimized);
            j.Str("title", media?.Title);
            j.Str("artist", media?.Artist);
            j.Str("album", media?.Album);
            j.Str("cover", media?.Cover);
            j.Bool("playing", media?.Playing ?? false);
            j.Bool("otherPlaying", media?.OtherPlaying ?? false);
            j.Num("pos", Math.Round(position, 1));
            j.Num("dur", media?.Duration ?? ui.Duration);
            j.Num("at", (now - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds);
            j.Num("volume", ui.Volume);
            j.Bool("shuffle", ui.Shuffle);
            j.Str("repeat", ui.Repeat);
            j.Bool("liked", ui.Liked);
            j.Str("note", _note);
            j.End();
            return j.ToString();
        }

        /// <summary>Sends the state to PhoneBox's push API; null removes it. Kept for a minute, so a bridge that stops leaves no stale player.</summary>
        private static bool Push(string json)
        {
            try
            {
                var url = "http://127.0.0.1:" + _port + "/api/push/" + Uri.EscapeDataString(_key) + (json == null ? "" : "?ttl=60");
                var request = (HttpWebRequest)WebRequest.Create(url);
                request.Method = json == null ? "DELETE" : "POST";
                request.Timeout = 3000;
                request.Proxy = null;
                if (json != null)
                {
                    var body = Encoding.UTF8.GetBytes(json);
                    request.ContentType = "application/json";
                    request.ContentLength = body.Length;
                    using (var s = request.GetRequestStream()) s.Write(body, 0, body.Length);
                }
                using (var response = (HttpWebResponse)request.GetResponse()) return (int)response.StatusCode < 300;
            }
            catch { return false; }
        }
    }

    /// <summary>Just enough JSON for one flat object.</summary>
    internal sealed class Json
    {
        private readonly StringBuilder _b = new StringBuilder();
        private bool _first = true;
        public void Begin() => _b.Append('{');
        public void End() => _b.Append('}');
        private void Key(string k) { if (!_first) _b.Append(','); _first = false; Quote(k); _b.Append(':'); }
        public void Str(string k, string v) { Key(k); if (v == null) _b.Append("null"); else Quote(v); }
        public void Bool(string k, bool? v) { Key(k); _b.Append(v == null ? "null" : v.Value ? "true" : "false"); }
        public void Num(string k, double? v) { Key(k); _b.Append(v == null || double.IsNaN(v.Value) || double.IsInfinity(v.Value) ? "null" : v.Value.ToString("0.###", CultureInfo.InvariantCulture)); }
        public void Num(string k, int? v) { Key(k); _b.Append(v == null ? "null" : v.Value.ToString(CultureInfo.InvariantCulture)); }
        private void Quote(string s)
        {
            _b.Append('"');
            foreach (var c in s)
            {
                switch (c)
                {
                    case '"': _b.Append("\\\""); break;
                    case '\\': _b.Append("\\\\"); break;
                    case '\n': _b.Append("\\n"); break;
                    case '\r': _b.Append("\\r"); break;
                    case '\t': _b.Append("\\t"); break;
                    default:
                        if (c < 0x20) _b.Append("\\u").Append(((int)c).ToString("x4"));
                        else _b.Append(c);
                        break;
                }
            }
            _b.Append('"');
        }
        public override string ToString() => _b.ToString();
    }
}
