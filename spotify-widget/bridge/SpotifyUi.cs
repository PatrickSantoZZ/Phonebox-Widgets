using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace SpotifyBridge
{
    /// <summary>
    /// The Spotify desktop app's own player bar, read and operated through Windows' accessibility interface (MSAA), the
    /// one screen readers use. Spotify offers it while its window is open, also behind other windows; a minimized window
    /// still reports its state but ignores clicks and keys.
    ///
    /// The controls are found by their place in the player bar, not by their (translated) names: the progress slider
    /// ("0:34/3:12") is the anchor, the five controls right before it are shuffle, previous, play / pause, next and
    /// repeat, the check box before shuffle is the heart, and the slider after it with a value from 0 to 1 is the volume.
    /// </summary>
    internal sealed class SpotifyUi
    {
        private const int RoleButton = 43, RoleCheckBox = 44, RoleSlider = 51;
        private const int StateChecked = 0x10, StateMixed = 0x20;
        private const int SelfFlagTakeFocus = 1;
        private const uint WmKeyDown = 0x0100, WmKeyUp = 0x0101;
        private const int VkUp = 0x26, VkDown = 0x28;

        private static readonly Regex TimePair = new Regex(@"^\s*(\d+(?::\d{1,2}){1,2})\s*/\s*(\d+(?::\d{1,2}){1,2})\s*$", RegexOptions.CultureInvariant);

        private IntPtr _window;
        private IAccessible _bar;
        private Controls _controls;

        public sealed class Controls
        {
            public Element Shuffle, Previous, PlayPause, Next, Repeat, Like, Progress, Mute, Volume;
        }

        public sealed class Element
        {
            public IAccessible Acc;
            public int Role, State;
            public string Name, Value;
            public bool Checked => (State & StateChecked) != 0;
            public bool Mixed => (State & StateMixed) != 0;
        }

        public sealed class Snapshot
        {
            public bool Found, Minimized;
            public bool? Shuffle, Liked;
            public string Repeat;       // "off", "all" or "one"
            public int? Volume;         // 0..100
            public double? Position, Duration;
        }

        public Snapshot Read()
        {
            var snap = new Snapshot();
            var controls = Locate();
            if (controls == null) return snap;
            snap.Found = true;
            snap.Minimized = Native.IsIconic(_window);
            if (controls.Shuffle != null) snap.Shuffle = controls.Shuffle.Checked;
            if (controls.Like != null) snap.Liked = controls.Like.Checked;
            if (controls.Repeat != null) snap.Repeat = controls.Repeat.Mixed ? "one" : controls.Repeat.Checked ? "all" : "off";
            if (controls.Volume != null && TryVolume(controls.Volume.Value, out var v)) snap.Volume = (int)Math.Round(v * 100);
            if (controls.Progress != null)
            {
                var m = TimePair.Match(controls.Progress.Value ?? "");
                if (m.Success) { snap.Position = Seconds(m.Groups[1].Value); snap.Duration = Seconds(m.Groups[2].Value); }
            }
            return snap;
        }

        public bool Minimized => _window != IntPtr.Zero && Native.IsIconic(_window);

        public string LastVolumeLog { get; private set; }

        /// <summary>Clicks a control ("shuffle", "repeat", "like", "mute", "play-pause", "next", "prev").</summary>
        public string Click(string which)
        {
            var c = Locate();
            if (c == null) return "Spotify is not running";
            if (Native.IsIconic(_window)) return "Spotify is minimized";
            Element e;
            switch (which)
            {
                case "shuffle": e = c.Shuffle; break;
                case "repeat": e = c.Repeat; break;
                case "like": e = c.Like; break;
                case "mute": e = c.Mute; break;
                case "play-pause": e = c.PlayPause; break;
                case "next": e = c.Next; break;
                case "prev": e = c.Previous; break;
                default: return "unknown control";
            }
            if (e == null) return "control not found";
            try { e.Acc.accDoDefaultAction(0); } catch (Exception ex) { _bar = null; return "click failed: " + ex.Message; }
            return null;
        }

        public enum Step { Done, Moved, Missed, Failed }

        /// <summary>
        /// One step of Spotify's volume slider toward <paramref name="target"/> percent: the slider gets the focus and one
        /// arrow key (10 %), posted to Spotify's window without bringing it forward. Spotify ignores a value set directly,
        /// mouse clicks follow the real mouse pointer, and while its window isn't active it drops some keys at random, so
        /// the caller repeats this until it reports Done and counts the misses.
        /// </summary>
        public Step StepVolume(int target, out int now)
        {
            now = -1;
            var c = Locate();
            if (c?.Volume == null || Native.IsIconic(_window)) return Step.Failed;
            var render = Native.RenderWindow(_window);
            if (render == IntPtr.Zero || !TryVolume(c.Volume.Value, out var v)) return Step.Failed;
            var current = v * 100;
            now = (int)Math.Round(current);
            if (Math.Abs(target - current) < 5) return Step.Done;
            try { c.Volume.Acc.accSelect(SelfFlagTakeFocus, 0); } catch { _bar = null; return Step.Failed; }
            Thread.Sleep(40);
            var vk = target > current ? VkUp : VkDown;
            Native.PostMessage(render, WmKeyDown, (IntPtr)vk, (IntPtr)0x01480001);
            Thread.Sleep(20);
            Native.PostMessage(render, WmKeyUp, (IntPtr)vk, unchecked((IntPtr)0xC1480001));
            for (var wait = 0; wait < 16; wait++)
            {
                Thread.Sleep(25);
                // the slider itself is cheap to ask; the whole bar only now and then, in case Spotify drew a new slider
                var fresh = wait % 6 == 5 ? Locate()?.Volume : c.Volume;
                if (fresh != null && TryVolume(Value(fresh.Acc), out var after) && Math.Abs(after * 100 - current) >= 1)
                {
                    now = (int)Math.Round(after * 100);
                    return Step.Moved;
                }
            }
            return Step.Missed;
        }

        /// <summary>Moves the volume to about <paramref name="target"/> percent (for "diag-volume"; the bridge itself steps from its own thread).</summary>
        public string SetVolume(int target)
        {
            var misses = 0;
            for (var i = 0; i < 40; i++)
            {
                var step = StepVolume(target, out var now);
                LastVolumeLog = "now=" + now + " misses=" + misses;
                if (step == Step.Done) return null;
                if (step == Step.Failed) return "Spotify is not running or minimized";
                if (step == Step.Missed && ++misses > 12) return "Spotify did not take the keys";
            }
            return null;
        }

        /// <summary>Spotify's volume in percent now, or null.</summary>
        public int? CurrentVolume()
        {
            var c = Locate();
            return c?.Volume != null && TryVolume(c.Volume.Value, out var v) ? (int)Math.Round(v * 100) : (int?)null;
        }

        // ------------------------------------------------------------------ finding the player bar

        /// <summary>The controls as they are now: the cached player bar is read again each time, and searched anew when it is gone.</summary>
        private Controls Locate()
        {
            var window = Native.SpotifyWindow();
            if (window == IntPtr.Zero) { _window = IntPtr.Zero; _bar = null; _controls = null; return null; }
            if (window != _window) { _window = window; _bar = null; }
            if (_bar != null)
            {
                var c = Identify(Flatten(_bar, 400));
                if (c != null) return _controls = c;
                _bar = null;
            }
            _bar = FindBar(window);
            return _controls = _bar == null ? null : Identify(Flatten(_bar, 400));
        }

        private static IAccessible FindBar(IntPtr window)
        {
            var root = Native.Root(window);
            if (root == null) return null;
            var path = new List<IAccessible>();
            if (!FindProgress(root, 0, path)) return null;
            // the lowest ancestor of the progress slider that also holds the volume slider: the player bar
            for (var i = path.Count - 1; i >= 0; i--)
            {
                var flat = Flatten(path[i], 400);
                if (Identify(flat)?.Volume != null) return path[i];
            }
            return null;
        }

        private static bool FindProgress(IAccessible node, int depth, List<IAccessible> path)
        {
            if (depth > 80) return false;
            var kids = Children(node);
            if (kids.Count == 0) return false;
            path.Add(node);
            foreach (var kid in kids)
            {
                if (Role(kid) == RoleSlider && TimePair.IsMatch(Value(kid) ?? "")) return true;
                if (FindProgress(kid, depth + 1, path)) return true;
            }
            path.RemoveAt(path.Count - 1);
            return false;
        }

        private static Controls Identify(List<Element> flat)
        {
            var p = flat.FindIndex(e => e.Role == RoleSlider && TimePair.IsMatch(e.Value ?? ""));
            if (p < 0) return null;
            var c = new Controls { Progress = flat[p] };
            // the five controls right before the progress slider
            var before = new List<Element>();
            for (var i = p - 1; i >= 0 && before.Count < 6; i--)
                if (flat[i].Role == RoleButton || flat[i].Role == RoleCheckBox) before.Insert(0, flat[i]);
            if (before.Count >= 5)
            {
                var five = before.GetRange(before.Count - 5, 5);
                if (five[0].Role == RoleCheckBox && five[4].Role == RoleCheckBox)
                {
                    c.Shuffle = five[0]; c.Previous = five[1]; c.PlayPause = five[2]; c.Next = five[3]; c.Repeat = five[4];
                    if (before.Count == 6 && before[0].Role == RoleCheckBox) c.Like = before[0];
                }
            }
            // the volume: the first slider after the progress with a value from 0 to 1, and the button before it mutes
            for (var i = p + 1; i < flat.Count; i++)
            {
                if (flat[i].Role == RoleSlider && TryVolume(flat[i].Value, out _))
                {
                    c.Volume = flat[i];
                    for (var j = i - 1; j > p; j--) if (flat[j].Role == RoleButton) { c.Mute = flat[j]; break; }
                    break;
                }
            }
            return c;
        }

        private static List<Element> Flatten(IAccessible node, int limit)
        {
            var list = new List<Element>();
            Walk(node, 0, list, limit);
            return list;
        }

        private static void Walk(IAccessible node, int depth, List<Element> list, int limit)
        {
            if (depth > 40 || list.Count >= limit) return;
            foreach (var kid in Children(node))
            {
                var role = Role(kid);
                if (role == RoleButton || role == RoleCheckBox || role == RoleSlider)
                    list.Add(new Element { Acc = kid, Role = role, State = State(kid), Name = Name(kid), Value = Value(kid) });
                Walk(kid, depth + 1, list, limit);
            }
        }

        private static List<IAccessible> Children(IAccessible node)
        {
            var result = new List<IAccessible>();
            int count;
            try { count = node.accChildCount; } catch { return result; }
            if (count <= 0) return result;
            var kids = new object[count];
            try { if (Native.AccessibleChildren(node, 0, count, kids, out var got) != 0) return result; count = got; }
            catch { return result; }
            for (var i = 0; i < count; i++) if (kids[i] is IAccessible a) result.Add(a);
            return result;
        }

        private static int Role(IAccessible a) { try { return a.get_accRole(0) is int r ? r : 0; } catch { return 0; } }
        private static int State(IAccessible a) { try { return a.get_accState(0) is int s ? s : 0; } catch { return 0; } }
        private static string Name(IAccessible a) { try { return a.get_accName(0); } catch { return null; } }
        private static string Value(IAccessible a) { try { return a.get_accValue(0); } catch { return null; } }

        private static bool TryVolume(string text, out double value) =>
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && value >= 0 && value <= 1;

        private static double Seconds(string text)
        {
            double total = 0;
            foreach (var part in text.Split(':')) total = total * 60 + int.Parse(part, CultureInfo.InvariantCulture);
            return total;
        }
    }

    [ComImport, Guid("618736E0-3C3D-11CF-810C-00AA00389B71"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    internal interface IAccessible
    {
        [return: MarshalAs(UnmanagedType.IDispatch)] object get_accParent();
        int accChildCount { get; }
        [return: MarshalAs(UnmanagedType.IDispatch)] object get_accChild(object child);
        string get_accName(object child);
        string get_accValue(object child);
        string get_accDescription(object child);
        object get_accRole(object child);
        object get_accState(object child);
        string get_accHelp(object child);
        int get_accHelpTopic(out string helpFile, object child);
        string get_accKeyboardShortcut(object child);
        object get_accFocus();
        object get_accSelection();
        string get_accDefaultAction(object child);
        void accSelect(int flags, object child);
        void accLocation(out int left, out int top, out int width, out int height, object child);
        object accNavigate(int direction, object start);
        object accHitTest(int x, int y);
        void accDoDefaultAction(object child);
        void put_accName(object child, string name);
        void put_accValue(object child, string value);
    }

    internal static class Native
    {
        private const uint ObjIdClient = 0xFFFFFFFC;
        private static Guid IidAccessible = new Guid("618736E0-3C3D-11CF-810C-00AA00389B71");

        [DllImport("oleacc.dll")]
        private static extern int AccessibleObjectFromWindow(IntPtr hwnd, uint id, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IAccessible acc);

        [DllImport("oleacc.dll")]
        public static extern int AccessibleChildren(IAccessible parent, int start, int count,
            [In, Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] object[] children, out int obtained);

        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        private delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumProc proc, IntPtr lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);

        public static IAccessible Root(IntPtr hwnd)
        {
            try { return AccessibleObjectFromWindow(hwnd, ObjIdClient, ref IidAccessible, out var acc) == 0 ? acc : null; }
            catch { return null; }
        }

        /// <summary>The Spotify desktop app's main window, or zero when it is not running (or closed to the tray).</summary>
        public static IntPtr SpotifyWindow()
        {
            foreach (var p in Process.GetProcessesByName("Spotify"))
            {
                try { if (p.MainWindowHandle != IntPtr.Zero) return p.MainWindowHandle; }
                catch { }
                finally { p.Dispose(); }
            }
            return IntPtr.Zero;
        }

        /// <summary>Chromium's page window inside Spotify; it exists only while the window is not minimized.</summary>
        public static IntPtr RenderWindow(IntPtr top)
        {
            var found = IntPtr.Zero;
            EnumChildWindows(top, (h, l) =>
            {
                var name = new StringBuilder(64);
                GetClassName(h, name, name.Capacity);
                if (name.ToString() == "Chrome_RenderWidgetHostHWND") { found = h; return false; }
                return true;
            }, IntPtr.Zero);
            return found;
        }
    }
}
