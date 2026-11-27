// SPDX-License-Identifier: GPL-2.0-or-later
// Reactive lighting engine. It runs on its own clock (1–30 updates per second, user setting),
// glides the sensor values with a time-based smoothing so colours flow between samples, and sends
// only what changed through LumeService's fast, coalesced writes.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Threading;

namespace LumeRgb
{
    public static class ColorTransition
    {
        // Interpolate hue with HSV value, avoiding the dark purple midpoint of
        // an RGB blue-to-red crossfade. Explicit black/brightness targets still dim.
        public static Color Mix(Color a, Color b, double t)
        {
            t = Math.Max(0, Math.Min(1, t));
            if (t == 0) return a; if (t == 1) return b;
            double av = Math.Max(a.R, Math.Max(a.G, a.B)) / 255.0;
            double bv = Math.Max(b.R, Math.Max(b.G, b.B)) / 255.0;
            double amin = Math.Min(a.R, Math.Min(a.G, a.B)) / 255.0;
            double bmin = Math.Min(b.R, Math.Min(b.G, b.B)) / 255.0;
            double sa = av == 0 ? 0 : (av - amin) / av, sb = bv == 0 ? 0 : (bv - bmin) / bv;
            double ha = a.GetHue(), hb = b.GetHue();
            if (sa < 0.0001) ha = hb; if (sb < 0.0001) hb = ha;
            double delta = (hb - ha + 540) % 360 - 180;
            double h = (ha + delta * t + 360) % 360, s = sa + (sb - sa) * t, v = av + (bv - av) * t;
            double c = v * s, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = v - c;
            double r = 0, g = 0, blue = 0;
            if (h < 60) { r = c; g = x; } else if (h < 120) { r = x; g = c; }
            else if (h < 180) { g = c; blue = x; } else if (h < 240) { g = x; blue = c; }
            else if (h < 300) { r = x; blue = c; } else { r = c; blue = x; }
            return Color.FromArgb((int)Math.Round((r + m) * 255), (int)Math.Round((g + m) * 255), (int)Math.Round((blue + m) * 255));
        }
    }

    public sealed class ReactiveEngine : IDisposable
    {
        readonly LumeService service;
        readonly ISensorSource sensors;
        readonly object gate = new object();
        readonly Dictionary<string, double> smoothed = new Dictionary<string, double>();
        readonly Dictionary<string, ZoneSetting> sent = new Dictionary<string, ZoneSetting>();
        readonly HashSet<string> controlled = new HashSet<string>();
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        readonly Thread thread;
        List<ZoneSetting> baseline;
        bool active, disposed;
        string lastPower;
        DateTime lastBoardWrite = DateTime.MinValue, statsAt = DateTime.UtcNow;
        int statsWrites; double writesPerSecond;
        public static readonly TimeSpan Backoff = TimeSpan.FromSeconds(10);
        // The board rewrites a 185-byte settings report per change; keep it at a pace its firmware handles well.
        public const double BoardMaxPerSecond = 15;
        public const string Keyboard = "X68HE";
        readonly Stopwatch clock = Stopwatch.StartNew();
        DateTime lastKeyboardFrame = DateTime.MinValue; bool lastLive = true;
        public const double KeepAliveSeconds = 1; // the controller itself re-sends the frame every 33 ms

        public ReactiveEngine(LumeService service, ISensorSource sensors) : this(service, sensors, true) { }
        public ReactiveEngine(LumeService service, ISensorSource sensors, bool autoRun)
        {
            this.service = service; this.sensors = sensors;
            Refresh();
            if (autoRun) { thread = new Thread(Run) { IsBackground = true, Name = "Lume reactions" }; thread.Start(); }
        }

        bool Wanted(PersonalSettings settings) { return settings.ReactionsEnabled && settings.Reactions.Any(r => r.Enabled && r.Keys.Count > 0); }

        // Call after the rules, the rhythm or the master switch change.
        public void Refresh()
        {
            bool want = Wanted(service.Settings);
            sensors.Want("rules", want);
            lock (gate)
            {
                // Keep the gliding values of rules that still exist, so changing the rhythm never makes colours jump.
                var ids = new HashSet<string>(service.Settings.Reactions.Select(r => r.Id));
                foreach (var gone in smoothed.Keys.Where(k => !ids.Contains(k)).ToList()) smoothed.Remove(gone);
                sent.Clear(); if (!want && active) Deactivate();
            }
            wake.Set();
        }
        public bool Active { get { lock (gate) return active; } }
        public double WritesPerSecond { get { lock (gate) return writesPerSecond; } }

        void Run()
        {
            var clock = Stopwatch.StartNew(); double last = 0;
            while (!disposed)
            {
                var settings = service.Settings;
                if (!Wanted(settings)) { lock (gate) if (active) Deactivate(); wake.WaitOne(1000); last = clock.Elapsed.TotalSeconds; continue; }
                double now = clock.Elapsed.TotalSeconds, dt = Math.Min(1, now - last); last = now;
                try { Step(dt); } catch (Exception e) { AppLog.Write("Reações: " + e); }
                int period = 1000 / Math.Max(1, Math.Min(30, settings.RateOrDefault));
                int rest = period - (int)((clock.Elapsed.TotalSeconds - now) * 1000);
                wake.WaitOne(Math.Max(5, rest));
            }
        }

        public static Color Gradient(Color low, Color? mid, Color high, double t)
        {
            t = Math.Max(0, Math.Min(1, t));
            if (mid.HasValue) return t < .5 ? Mix(low, mid.Value, t * 2) : Mix(mid.Value, high, (t - .5) * 2);
            return Mix(low, high, t);
        }
        static Color Mix(Color a, Color b, double t)
        {
            return ColorTransition.Mix(a, b, t);
        }
        // What a rule asks for at a given sensor value (the page preview uses the same maths in JS).
        public static ZoneSetting Evaluate(ReactiveRule rule, string key, double value)
        {
            double t = (value - rule.Min) / (rule.Max - rule.Min);
            var low = SettingsStore.ParseColor(rule.ColorLow); var high = SettingsStore.ParseColor(rule.ColorHigh);
            Color? mid = rule.ColorMid == null ? (Color?)null : SettingsStore.ParseColor(rule.ColorMid);
            bool alert = rule.AlertAbove.HasValue && value >= rule.AlertAbove.Value;
            int brightness = rule.Brightness <= 0 ? 100 : rule.Brightness;
            if (rule.Mode == "brightness") brightness = (int)Math.Round(Math.Max(5, Math.Min(100, 100 * t)) * brightness / 100.0);
            return new ZoneSetting { Key = key, Color = rule.Mode == "brightness" ? high : Gradient(low, mid, high, t),
                BrightnessPercent = Math.Max(1, brightness), Effect = alert ? "Breathing" : "Static", SpeedPercent = 100 };
        }
        // Seconds for the light to cover ~63% of a jump (0 = instant).
        public static double TimeConstant(int smoothing)
        {
            return smoothing <= 0 ? 0 : 0.03 + Math.Pow(Math.Min(100, smoothing) / 100.0, 2) * 2.5;
        }

        public void Step(double dt)
        {
            lock (gate)
            {
                if (disposed) return;
                var settings = service.Settings;
                if (!Wanted(settings)) { if (active) Deactivate(); return; }
                var snap = service.Snapshot();
                if (snap.Power != lastPower) { sent.Clear(); lastPower = snap.Power; } // "Ligar" restored other colours
                if (!snap.Connected || snap.Power == "off" || snap.PowerPending || snap.Busy) return;
                if (DateTime.UtcNow - service.LastReactiveFailure < Backoff) return;
                if (!active) { baseline = service.CurrentSettings(); active = true; sent.Clear(); }
                UpdateStats();

                bool live = service.KeyboardLive; // native live mode (frames) or classic commands for the keyboard
                if (live != lastLive) { lastLive = live; sent.Remove(Keyboard); }
                double tau = TimeConstant(settings.SmoothingOrDefault);
                double alpha = tau <= 0 ? 1 : 1 - Math.Exp(-Math.Max(0, dt) / tau);
                var targets = new Dictionary<string, ZoneSetting>();
                // Zones the user switched off stay off, even if another zone is lit (state "mixed").
                var switchedOff = service.SwitchedOffKeys();
                foreach (var rule in settings.Reactions.Where(r => r.Enabled))
                {
                    var reading = sensors.Get(rule.Sensor);
                    if (reading == null || !reading.Available) continue;
                    double previous, value = reading.Value;
                    if (smoothed.TryGetValue(rule.Id, out previous)) value = previous + alpha * (value - previous);
                    smoothed[rule.Id] = value;
                    foreach (var key in rule.Keys)
                    {
                        if (!snap.Zones.Any(z => z.Key == key) || switchedOff.Contains(key)) continue;
                        var target = Evaluate(rule, key, value);
                        if (key == Keyboard && live && target.Effect == "Breathing")
                        {
                            // The streamed keyboard breathes in software: a smooth pulse without changing its mode.
                            double phase = 0.5 + 0.5 * Math.Cos(2 * Math.PI * clock.Elapsed.TotalSeconds / 1.4);
                            target.BrightnessPercent = Math.Max(1, (int)Math.Round(target.BrightnessPercent * (0.15 + 0.85 * phase)));
                            target.Effect = "Static";
                        }
                        targets[key] = target;
                    }
                }
                controlled.UnionWith(targets.Keys);
                // Zones removed from every enabled rule (rule switched off, deleted or edited) go back to how they were.
                var wanted = new HashSet<string>(settings.Reactions.Where(r => r.Enabled).SelectMany(r => r.Keys));
                var released = controlled.Where(k => !wanted.Contains(k)).ToList();
                if (released.Count > 0) Release(released);

                var changes = new List<ZoneSetting>();
                foreach (var target in targets.Values)
                {
                    var zone = snap.Zones.First(z => z.Key == target.Key);
                    ZoneSetting last;
                    // Someone else changed the zone (Studio, profile, a periodic read-back): forget what we sent.
                    if (sent.TryGetValue(target.Key, out last) && StateDiffers(zone, last, live)) sent.Remove(target.Key);
                    // Keep the live mode fed like the manufacturer's app does (it streams continuously).
                    bool keepAlive = live && target.Key == Keyboard && (DateTime.UtcNow - lastKeyboardFrame).TotalSeconds >= KeepAliveSeconds;
                    if (!sent.TryGetValue(target.Key, out last) || Visible(last, target, live) || keepAlive) changes.Add(target);
                }
                if (changes.Any(c => c.Key == Keyboard)) lastKeyboardFrame = DateTime.UtcNow;
                if (changes.Any(c => LumeService.BoardKeys.Contains(c.Key)))
                {
                    if ((DateTime.UtcNow - lastBoardWrite).TotalSeconds < 1 / BoardMaxPerSecond) changes.RemoveAll(c => LumeService.BoardKeys.Contains(c.Key));
                    else lastBoardWrite = DateTime.UtcNow;
                }
                if (changes.Count == 0) return;
                foreach (var c in changes) sent[c.Key] = c;
                service.ApplyReactive(changes);
            }
        }
        static int Level(string key, int brightness) { return key == "X68HE" ? (brightness + 12) / 25 : (brightness + 5) / 10; }
        // Is the new target different enough to be worth a USB write? (1/255 colour steps, physical brightness levels)
        static bool Visible(ZoneSetting a, ZoneSetting b, bool live)
        {
            // The live keyboard is streamed with software dimming, so any brightness step counts.
            bool brightness = a.Key == Keyboard && live ? Math.Abs(a.BrightnessPercent - b.BrightnessPercent) >= 2 : Level(a.Key, a.BrightnessPercent) != Level(b.Key, b.BrightnessPercent);
            return a.Effect != b.Effect || brightness ||
                Math.Abs(a.Color.R - b.Color.R) > 1 || Math.Abs(a.Color.G - b.Color.G) > 1 || Math.Abs(a.Color.B - b.Color.B) > 1;
        }
        static bool StateDiffers(RgbZone zone, ZoneSetting sentValue, bool live)
        {
            if (zone.Key == Keyboard && live)
            {
                // Streaming: the zone shows the live-mode effect; anything else means someone changed it.
                if (zone.Effect != LumeService.StreamEffect || Math.Abs(zone.CurrentBrightnessPercent - sentValue.BrightnessPercent) > 3) return true;
            }
            else if (Level(zone.Key, zone.CurrentBrightnessPercent) != Level(zone.Key, sentValue.BrightnessPercent) || zone.Effect != sentValue.Effect) return true;
            return Math.Abs(zone.CurrentColor.R - sentValue.Color.R) > 6 || Math.Abs(zone.CurrentColor.G - sentValue.Color.G) > 6 || Math.Abs(zone.CurrentColor.B - sentValue.Color.B) > 6;
        }
        void UpdateStats()
        {
            double seconds = (DateTime.UtcNow - statsAt).TotalSeconds;
            if (seconds < 1) return;
            int writes = service.ReactiveWrites;
            writesPerSecond = Math.Round((writes - statsWrites) / seconds, 1); statsWrites = writes; statsAt = DateTime.UtcNow;
        }
        // When reactions are switched off, controlled zones go back to how they were before.
        void Deactivate()
        {
            active = false; writesPerSecond = 0;
            Release(controlled.ToList());
            baseline = null; sent.Clear(); smoothed.Clear();
        }
        void Release(List<string> keys)
        {
            var restore = baseline == null ? new List<ZoneSetting>() : baseline.Where(b => keys.Contains(b.Key)).ToList();
            foreach (var k in keys) { controlled.Remove(k); sent.Remove(k); }
            if (restore.Count == 0) return;
            try
            {
                // Lights off: put the pre-reaction state into what "Ligar" will restore instead of switching them on.
                if (service.Snapshot().Power == "off") { service.RestoreIntoPowerMemory(restore); return; }
                service.Apply(restore).ContinueWith(t => { if (t.IsFaulted) AppLog.Write("Reações (restaurar): " + t.Exception.InnerException); });
            }
            catch (Exception e) { AppLog.Write("Reações (restaurar): " + e); }
        }
        public void Dispose()
        {
            lock (gate) disposed = true; wake.Set();
            if (thread != null) try { thread.Join(1000); } catch { }
            sensors.Want("rules", false);
            // Closing the app: give the zones back their pre-reaction look, so the keyboard does not stay
            // in the live mode showing a frozen frame after the Lume is gone.
            bool restore; lock (gate) { restore = active; if (active) Deactivate(); }
            if (restore) try { service.Idle().Wait(4000); } catch { }
        }
    }
}
