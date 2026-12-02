// ShotFrame: a recording overlay for OBS Studio on Windows.
//
// It shows what OBS is recording without being recorded itself:
//   - On a screen wider than 16:9 it dims the side strips outside the centred
//     16:9 area and draws a thin line at each edge of the recorded area.
//   - It outlines the camera bubble of the live scene.
//   - A badge names the live scene. While OBS records it shows a pulsing red dot
//     and the running time; paused turns it amber, and the frame lines with it.
//   - It owns the record keys: start is one press, but stop and pause need a
//     second press within two seconds, so a stray key never ends a take.
//
// Every overlay window is click-through, never takes focus and is excluded from
// screen capture, so none of it can reach a recording.
//
// OBS state comes from obs-websocket v5 (built into OBS 28 and later). The port
// and password are read from OBS's own websocket config unless settings.ini
// gives them.
//
// Build: build.ps1 (the .NET Framework 4 compiler that ships with Windows).
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("ShotFrame")]
[assembly: AssemblyProduct("ShotFrame")]
[assembly: AssemblyDescription("Recording overlay for OBS Studio")]
[assembly: AssemblyCopyright("Copyright (c) 2026 Virus7976. MIT License.")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]
[assembly: AssemblyInformationalVersion("1.0.0")]

namespace ShotFrame
{
    /// <summary>One global key, parsed from text such as "Ctrl+Alt+Shift+R".</summary>
    internal sealed class KeySpec
    {
        public int Modifiers;
        public int VirtualKey;
        public string Text;

        public static KeySpec Parse(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            KeySpec spec = new KeySpec();
            spec.Text = text.Trim();
            foreach (string raw in text.Split('+'))
            {
                string part = raw.Trim().ToLowerInvariant();
                if (part.Length == 0) return null;
                if (part == "ctrl" || part == "control") spec.Modifiers |= 0x2;
                else if (part == "alt") spec.Modifiers |= 0x1;
                else if (part == "shift") spec.Modifiers |= 0x4;
                else if (part == "win") spec.Modifiers |= 0x8;
                else
                {
                    if (spec.VirtualKey != 0) return null;
                    string name = part.Length == 1 && char.IsDigit(part[0]) ? "D" + part : part;
                    Keys key;
                    if (!Enum.TryParse(name, true, out key)) return null;
                    spec.VirtualKey = (int)key;
                }
            }
            if (spec.VirtualKey == 0 || spec.Modifiers == 0) return null; // a bare key would steal typing
            return spec;
        }
    }

    /// <summary>settings.ini: one key = value per line, # starts a comment.</summary>
    internal sealed class Settings
    {
        public string Frame = "auto";
        public int Dim = 96;
        public int LineAlpha = 210;
        public float LineWidth = 2f;
        public Color LineColor = Color.White;
        public bool StartVisible = true;
        public bool Badge = true;
        public bool ShowCameraBox = true;
        public int BoxAlpha = 150;
        public float BoxWidth = 2f;
        public int BoxInset = 3;
        public int PollMs = 200;
        public int ConfirmMs = 2000;
        public bool ExcludeFromCapture = true;
        public string CameraSource = "Webcam";
        public string CameraExtras = "";
        public string ObsHost = "127.0.0.1";
        public int ObsPort;            // 0 = read from OBS
        public string ObsPassword;     // null = read from OBS
        public bool LaunchObs = true;
        public string ObsArgs = "--minimize-to-tray --disable-shutdown-check";
        public bool StartMenu = true;
        public string KeyFrame = "Ctrl+Alt+F";
        public string KeyCamera = "Ctrl+Alt+C";
        public string KeyRecord = "Ctrl+Alt+Shift+R";
        public string KeyPause = "Ctrl+Alt+Shift+P";
        public string KeyFolder = "Ctrl+Alt+Shift+O";
        public string KeyLaunch = "Ctrl+Alt+Shift+B";

        public const string Template =
@"# ShotFrame settings. Save this file, then use the tray icon > Reload settings.
# A line that starts with # is ignored. Delete a line to use the default.

# Which part of the screen OBS records.
#   auto = the centred 16:9 area when the screen is wider than 16:9
#   full = the whole screen (no side strips)
frame = auto

# Look of the frame guide.
dim = 96              # side strip darkness, 0-255
linealpha = 210       # frame line strength, 0-255
linewidth = 2
linecolor = 255,255,255
startvisible = 1      # 0 starts with the guide hidden
badge = 1             # the scene and REC badge
camerabox = 1         # outline the camera bubble

# Keys. Each needs at least one of Ctrl, Alt, Shift or Win. Leave empty to turn one off.
key.frame = Ctrl+Alt+F          # show or hide the guide
key.camera = Ctrl+Alt+C         # camera bubble on or off
key.record = Ctrl+Alt+Shift+R   # start; press twice to stop
key.pause = Ctrl+Alt+Shift+P    # press twice to pause; once to resume
key.folder = Ctrl+Alt+Shift+O   # open the recordings folder
key.launch = Ctrl+Alt+Shift+B   # Start menu shortcut key: opens ShotFrame from anywhere

confirmms = 2000      # how long the second press may take, in ms

# OBS.
camerasource = Webcam # the camera source's name in your scenes
cameraextras =        # also toggle items whose name starts with this (a border, say)
launchobs = 1         # start OBS if it is not running
obsargs = --minimize-to-tray --disable-shutdown-check
# obsport = 4455      # normally read from OBS's websocket settings
# obspassword =       # normally read from OBS's websocket settings

# Windows.
startmenu = 1         # keep a Start menu shortcut with key.launch on it
excludefromcapture = 1
";

        public static Settings Load(string path, List<string> problems)
        {
            Settings s = new Settings();
            if (!File.Exists(path)) return s;
            foreach (string raw in File.ReadAllLines(path))
            {
                string line = raw.Replace('\t', ' ').Trim();
                if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
                // A comment after a value needs a space before the # so a
                // password may still contain one.
                int hash = line.IndexOf(" #", StringComparison.Ordinal);
                if (hash >= 0) line = line.Substring(0, hash).Trim();
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line.Substring(0, eq).Trim().ToLowerInvariant();
                string value = line.Substring(eq + 1).Trim();
                if (!s.Apply(key, value)) problems.Add(key + " = " + value);
            }
            return s;
        }

        private bool Apply(string key, string v)
        {
            switch (key)
            {
                case "frame": Frame = v.ToLowerInvariant(); return Frame == "auto" || Frame == "full";
                case "dim": return Int(v, 0, 255, ref Dim);
                case "linealpha": return Int(v, 0, 255, ref LineAlpha);
                case "linewidth": return Float(v, ref LineWidth);
                case "linecolor": return ColorOf(v, ref LineColor);
                case "startvisible": return Bool(v, ref StartVisible);
                case "badge": return Bool(v, ref Badge);
                case "camerabox": return Bool(v, ref ShowCameraBox);
                case "boxalpha": return Int(v, 0, 255, ref BoxAlpha);
                case "boxwidth": return Float(v, ref BoxWidth);
                case "boxinset": return Int(v, 0, 50, ref BoxInset);
                case "pollms": return Int(v, 80, 5000, ref PollMs);
                case "confirmms": return Int(v, 500, 10000, ref ConfirmMs);
                case "excludefromcapture": return Bool(v, ref ExcludeFromCapture);
                case "camerasource": CameraSource = v; return v.Length > 0;
                case "cameraextras": CameraExtras = v; return true;
                case "obshost": ObsHost = v; return v.Length > 0;
                case "obsport": return Int(v, 1, 65535, ref ObsPort);
                case "obspassword": ObsPassword = v; return true;
                case "launchobs": return Bool(v, ref LaunchObs);
                case "obsargs": ObsArgs = v; return true;
                case "startmenu": return Bool(v, ref StartMenu);
                case "key.frame": KeyFrame = v; return KeyOk(v);
                case "key.camera": KeyCamera = v; return KeyOk(v);
                case "key.record": KeyRecord = v; return KeyOk(v);
                case "key.pause": KeyPause = v; return KeyOk(v);
                case "key.folder": KeyFolder = v; return KeyOk(v);
                case "key.launch": KeyLaunch = v; return KeyOk(v);
            }
            return false;
        }

        private static bool KeyOk(string v) { return v.Length == 0 || KeySpec.Parse(v) != null; }

        private static bool Int(string v, int min, int max, ref int target)
        {
            int n;
            if (!int.TryParse(v, out n) || n < min || n > max) return false;
            target = n;
            return true;
        }

        private static bool Float(string v, ref float target)
        {
            float n;
            if (!float.TryParse(v, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out n) || n <= 0 || n > 50) return false;
            target = n;
            return true;
        }

        private static bool Bool(string v, ref bool target)
        {
            string t = v.ToLowerInvariant();
            if (t == "1" || t == "true" || t == "yes" || t == "on") { target = true; return true; }
            if (t == "0" || t == "false" || t == "no" || t == "off") { target = false; return true; }
            return false;
        }

        private static bool ColorOf(string v, ref Color target)
        {
            string t = v.Trim();
            try
            {
                if (t.StartsWith("#") && t.Length == 7)
                {
                    target = Color.FromArgb(Convert.ToInt32(t.Substring(1, 2), 16),
                        Convert.ToInt32(t.Substring(3, 2), 16), Convert.ToInt32(t.Substring(5, 2), 16));
                    return true;
                }
                string[] p = t.Split(',');
                if (p.Length != 3) return false;
                target = Color.FromArgb(int.Parse(p[0].Trim()), int.Parse(p[1].Trim()), int.Parse(p[2].Trim()));
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    /// <summary>Keeps a window out of screenshots and screen recordings (Windows 10 2004 and later).</summary>
    internal static class Capture
    {
        private const int WDA_EXCLUDEFROMCAPTURE = 0x11;

        [DllImport("user32.dll")]
        private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, int affinity);

        public static bool Exclude(IntPtr handle)
        {
            try { return SetWindowDisplayAffinity(handle, WDA_EXCLUDEFROMCAPTURE); }
            catch (Exception) { return false; }
        }
    }

    /// <summary>One borderless, click-through overlay window.</summary>
    internal sealed class OverlayForm : Form
    {
        private const int WS_EX_TRANSPARENT = 0x20;
        private const int WS_EX_TOOLWINDOW = 0x80;
        private const int WS_EX_NOACTIVATE = 0x08000000;

        public OverlayForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            BackColor = Color.Black;
        }

        protected override bool ShowWithoutActivation
        {
            get { return true; }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                return cp;
            }
        }
    }

    internal enum RecState { Idle, Recording, Paused }

    /// <summary>Everything the badge shows at one moment.</summary>
    internal sealed class BadgeView
    {
        public string Mode = "NO OBS";
        public bool Camera;
        public RecState Rec = RecState.Idle;
        public long ElapsedMs;
        public string Prompt;          // "Press again to stop", or null
        public double PromptLeft;      // 1 → 0 while the prompt waits
        public bool Danger;            // the prompt is for stopping

        public string Key()
        {
            return Mode + "|" + Camera + "|" + Rec + "|" + (ElapsedMs / 1000) + "|" + Prompt;
        }
    }

    /// <summary>
    /// Click-through pill in the left strip: the live scene, and while OBS records,
    /// a pulsing red dot and the running time. Paused turns the whole pill amber.
    /// Drawn as a per-pixel-alpha layered window so the corners and shadow are soft.
    /// </summary>
    internal sealed class BadgeForm : Form
    {
        private const int WS_EX_TRANSPARENT = 0x20;
        private const int WS_EX_TOOLWINDOW = 0x80;
        private const int WS_EX_LAYERED = 0x80000;
        private const int WS_EX_NOACTIVATE = 0x08000000;

        public const int Pad = 12;     // room for the shadow around the pill
        private const int PillHeight = 36;

        private static readonly Color Ink = Color.FromArgb(244, 244, 246);
        private static readonly Color Muted = Color.FromArgb(150, 150, 160);
        private static readonly Color Red = Color.FromArgb(255, 69, 58);
        private static readonly Color Amber = Color.FromArgb(255, 176, 32);

        private static readonly Font LabelFont = new Font("Segoe UI Semibold", 10f, FontStyle.Regular);
        private static readonly Font TimeFont = new Font("Segoe UI", 10f, FontStyle.Regular);
        private static readonly StringFormat Tight = MakeFormat();

        private BadgeView view = new BadgeView();
        private string lastKey;
        private Point anchor;

        public BadgeForm(Point topLeft)
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            anchor = new Point(topLeft.X - Pad, topLeft.Y - Pad);
            Location = anchor;
            Size = new Size(1, 1);
        }

        public bool Animating
        {
            get { return view.Rec != RecState.Idle || view.Prompt != null; }
        }

        protected override bool ShowWithoutActivation
        {
            get { return true; }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_LAYERED;
                return cp;
            }
        }

        /// <summary>Redraws when something visible changed, or every frame while animating.</summary>
        public void SetView(BadgeView next, bool force)
        {
            view = next;
            string key = next.Key();
            if (!force && key == lastKey && !Animating) return;
            lastKey = key;
            if (!IsHandleCreated) CreateHandle();
            using (Bitmap frame = Draw(view, Environment.TickCount / 1000.0))
            {
                Push(frame);
            }
        }

        private static StringFormat MakeFormat()
        {
            StringFormat format = (StringFormat)StringFormat.GenericTypographic.Clone();
            format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoWrap;
            return format;
        }

        private static string Clock(long ms)
        {
            TimeSpan t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
            return t.TotalHours >= 1
                ? string.Format("{0}:{1:00}:{2:00}", (int)t.TotalHours, t.Minutes, t.Seconds)
                : string.Format("{0:00}:{1:00}", t.Minutes, t.Seconds);
        }

        private static Color Fade(Color c, double alpha)
        {
            return Color.FromArgb(Math.Max(0, Math.Min(255, (int)(c.A * alpha))), c.R, c.G, c.B);
        }

        private static System.Drawing.Drawing2D.GraphicsPath Pill(RectangleF r)
        {
            System.Drawing.Drawing2D.GraphicsPath path = new System.Drawing.Drawing2D.GraphicsPath();
            float d = r.Height;
            path.AddArc(r.Left, r.Top, d, d, 90, 180);
            path.AddArc(r.Right - d, r.Top, d, d, 270, 180);
            path.CloseFigure();
            return path;
        }

        /// <summary>One run of text or a glyph, laid out left to right.</summary>
        private sealed class Part
        {
            public string Text;
            public Font Font;
            public Color Color;
            public float Width;
            public float Gap;
            public string Glyph;       // "rec", "pause", "ring", "sep"
        }

        /// <summary>Renders one badge frame. Public so --render can write it to a PNG.</summary>
        public static Bitmap Draw(BadgeView v, double seconds)
        {
            List<Part> parts = new List<Part>();
            bool paused = v.Rec == RecState.Paused;
            bool recording = v.Rec == RecState.Recording;
            // Paused breathes so it is seen from the corner of the eye.
            double breathe = paused ? 0.6 + 0.4 * (0.5 + 0.5 * Math.Cos(seconds * Math.PI * 2 / 1.1)) : 1.0;
            string mode = v.Mode + (v.Camera ? "  ·  CAM" : string.Empty);

            if (v.Prompt != null)
            {
                Color tone = v.Danger ? Red : Amber;
                parts.Add(new Part { Glyph = v.Danger ? "rec" : "pause", Color = tone, Width = 10, Gap = 10 });
                parts.Add(new Part { Text = v.Prompt, Font = LabelFont, Color = Ink });
            }
            else if (recording || paused)
            {
                Color tone = paused ? Fade(Amber, breathe) : Red;
                parts.Add(new Part { Glyph = paused ? "pause" : "rec", Color = tone, Width = 10, Gap = 10 });
                parts.Add(new Part { Text = paused ? "PAUSED" : "REC", Font = LabelFont, Color = paused ? tone : Ink, Gap = 8 });
                parts.Add(new Part { Text = Clock(v.ElapsedMs), Font = TimeFont, Color = paused ? Fade(Amber, 0.8) : Ink, Gap = 0 });
                parts.Add(new Part { Glyph = "sep", Color = Color.FromArgb(60, 255, 255, 255), Width = 1, Gap = 0 });
                parts.Add(new Part { Text = mode, Font = LabelFont, Color = Muted });
            }
            else
            {
                bool live = v.Mode != "NO OBS";
                parts.Add(new Part { Glyph = "ring", Color = live ? Color.FromArgb(120, 200, 140) : Muted, Width = 8, Gap = 10 });
                parts.Add(new Part { Text = mode, Font = LabelFont, Color = live ? Ink : Muted });
            }

            float textWidth = 0;
            using (Bitmap probe = new Bitmap(1, 1))
            using (Graphics m = Graphics.FromImage(probe))
            {
                foreach (Part p in parts)
                {
                    if (p.Text != null)
                    {
                        string sample = p.Font == TimeFont ? Clock(v.ElapsedMs).Replace('1', '0') : p.Text;
                        p.Width = m.MeasureString(sample, p.Font, 1000, Tight).Width;
                    }
                    if (p.Glyph == "sep") { p.Gap = 0; }
                    textWidth += p.Width + p.Gap;
                }
            }
            // The divider takes 12 px of air on each side.
            foreach (Part p in parts) if (p.Glyph == "sep") textWidth += 24;

            int pillWidth = (int)Math.Ceiling(16 + textWidth + 18);
            pillWidth = Math.Max(132, pillWidth);
            Bitmap bmp = new Bitmap(pillWidth + 2 * Pad, PillHeight + 2 * Pad, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);

                RectangleF pill = new RectangleF(Pad, Pad, pillWidth, PillHeight);

                // Soft shadow: a few widening rings of faint black.
                for (int i = 6; i >= 1; i--)
                {
                    RectangleF s = pill;
                    s.Inflate(i * 1.4f, i * 1.4f);
                    s.Offset(0, 2);
                    using (System.Drawing.Drawing2D.GraphicsPath sp = Pill(s))
                    using (SolidBrush sb = new SolidBrush(Color.FromArgb(9, 0, 0, 0)))
                    {
                        g.FillPath(sb, sp);
                    }
                }

                Color fill = paused ? Color.FromArgb(242, 44, 31, 8) : Color.FromArgb(238, 17, 17, 21);
                Color line = v.Prompt != null ? Fade(v.Danger ? Red : Amber, 0.9)
                    : paused ? Fade(Amber, 0.35 + 0.4 * breathe)
                    : recording ? Color.FromArgb(70, 255, 69, 58)
                    : Color.FromArgb(28, 255, 255, 255);

                using (System.Drawing.Drawing2D.GraphicsPath path = Pill(pill))
                {
                    using (SolidBrush fb = new SolidBrush(fill)) g.FillPath(fb, path);

                    if (v.Prompt != null)
                    {
                        // A thin bar along the bottom runs out as the prompt expires.
                        Region old = g.Clip;
                        g.SetClip(path);
                        float w = (float)(pill.Width * Math.Max(0, Math.Min(1, v.PromptLeft)));
                        using (SolidBrush bar = new SolidBrush(Fade(v.Danger ? Red : Amber, 0.85)))
                        {
                            g.FillRectangle(bar, pill.Left, pill.Bottom - 3, w, 3);
                        }
                        g.Clip = old;
                    }

                    // A faint top highlight gives the pill a little depth.
                    using (Pen hi = new Pen(Color.FromArgb(14, 255, 255, 255)))
                    {
                        g.DrawLine(hi, pill.Left + pill.Height / 2, pill.Top + 1, pill.Right - pill.Height / 2, pill.Top + 1);
                    }
                    using (Pen pen = new Pen(line, 1f)) g.DrawPath(pen, path);
                }

                float x = pill.Left + 16;
                float mid = pill.Top + pill.Height / 2f;
                foreach (Part p in parts)
                {
                    if (p.Glyph == "rec")
                    {
                        double phase = (seconds % 1.6) / 1.6;
                        float halo = 5 + (float)(7 * phase);
                        using (SolidBrush h = new SolidBrush(Fade(p.Color, 0.38 * (1 - phase))))
                        {
                            g.FillEllipse(h, x + 5 - halo, mid - halo, 2 * halo, 2 * halo);
                        }
                        using (SolidBrush b = new SolidBrush(p.Color)) g.FillEllipse(b, x, mid - 5, 10, 10);
                    }
                    else if (p.Glyph == "pause")
                    {
                        using (SolidBrush b = new SolidBrush(p.Color))
                        {
                            g.FillRectangle(b, x + 1, mid - 5, 3, 10);
                            g.FillRectangle(b, x + 6, mid - 5, 3, 10);
                        }
                    }
                    else if (p.Glyph == "ring")
                    {
                        using (SolidBrush b = new SolidBrush(p.Color)) g.FillEllipse(b, x, mid - 4, 8, 8);
                    }
                    else if (p.Glyph == "sep")
                    {
                        x += 12;
                        using (Pen pen = new Pen(p.Color)) g.DrawLine(pen, x, mid - 8, x, mid + 8);
                        x += 12;
                    }
                    else
                    {
                        float h = p.Font.GetHeight(g);
                        using (SolidBrush b = new SolidBrush(p.Color))
                        {
                            g.DrawString(p.Text, p.Font, b, x, mid - h / 2f - 0.5f, Tight);
                        }
                    }
                    x += p.Width + p.Gap;
                }
            }
            return bmp;
        }

        // ---- layered-window plumbing -------------------------------------------------

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X, Y; public POINT(int x, int y) { X = x; Y = y; } }

        [StructLayout(LayoutKind.Sequential)]
        private struct SIZE { public int Cx, Cy; public SIZE(int cx, int cy) { Cx = cx; Cy = cy; } }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct BLENDFUNCTION { public byte Op, Flags, Alpha, Format; }

        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hDC);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr hObject);
        [DllImport("user32.dll")]
        private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst,
            ref SIZE psize, IntPtr hdcSrc, ref POINT pprSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);

        private void Push(Bitmap frame)
        {
            IntPtr screenDc = GetDC(IntPtr.Zero);
            IntPtr memDc = CreateCompatibleDC(screenDc);
            IntPtr hBitmap = frame.GetHbitmap(Color.FromArgb(0));
            IntPtr old = SelectObject(memDc, hBitmap);
            try
            {
                POINT dst = new POINT(anchor.X, anchor.Y);
                SIZE size = new SIZE(frame.Width, frame.Height);
                POINT src = new POINT(0, 0);
                BLENDFUNCTION blend = new BLENDFUNCTION { Op = 0, Flags = 0, Alpha = 255, Format = 1 };
                UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, 2);
            }
            finally
            {
                SelectObject(memDc, old);
                DeleteObject(hBitmap);
                DeleteDC(memDc);
                ReleaseDC(IntPtr.Zero, screenDc);
            }
        }
    }

    /// <summary>Window that owns one global hotkey.</summary>
    internal sealed class HotkeyWindow : NativeWindow, IDisposable
    {
        private const int WM_HOTKEY = 0x0312;
        private const int MOD_NOREPEAT = 0x4000;

        private readonly int id;

        public event EventHandler Pressed;
        public bool Registered { get; private set; }
        public string Name;

        public HotkeyWindow(int id, int modifiers, int virtualKey)
        {
            this.id = id;
            CreateHandle(new CreateParams());
            Registered = RegisterHotKey(Handle, id, modifiers | MOD_NOREPEAT, virtualKey);
        }

        [DllImport("user32.dll")]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, int fsModifiers, int vk);

        [DllImport("user32.dll")]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY && m.WParam.ToInt32() == id)
            {
                EventHandler handler = Pressed;
                if (handler != null) handler(this, EventArgs.Empty);
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            if (Registered) UnregisterHotKey(Handle, id);
            DestroyHandle();
        }
    }

    /// <summary>Minimal obs-websocket v5 client: identify once, then request/response.</summary>
    internal sealed class ObsLink
    {
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        private ClientWebSocket socket;
        private int nextRequestId;

        public bool Connected
        {
            get { return socket != null && socket.State == WebSocketState.Open; }
        }

        public bool Connect(string host, int port, string password)
        {
            Close();
            ClientWebSocket fresh = new ClientWebSocket();
            fresh.ConnectAsync(new Uri("ws://" + host + ":" + port), CancellationToken.None)
                .GetAwaiter().GetResult();
            socket = fresh;

            Dictionary<string, object> hello = Read();
            if (hello == null) return Fail();
            Dictionary<string, object> identify = new Dictionary<string, object>();
            identify["rpcVersion"] = 1;
            if (hello.ContainsKey("d"))
            {
                Dictionary<string, object> helloData = hello["d"] as Dictionary<string, object>;
                if (helloData != null && helloData.ContainsKey("authentication"))
                {
                    Dictionary<string, object> auth = helloData["authentication"] as Dictionary<string, object>;
                    string salt = (string)auth["salt"];
                    string challenge = (string)auth["challenge"];
                    identify["authentication"] =
                        Sha256B64(Sha256B64(password + salt) + challenge);
                }
            }
            Send(Envelope(1, identify));
            Dictionary<string, object> identified = Read();
            if (identified == null) return Fail();
            object op = identified["op"];
            return Convert.ToInt32(op) == 2;
        }

        private bool Fail()
        {
            Close();
            return false;
        }

        public void Close()
        {
            if (socket == null) return;
            try
            {
                if (socket.State == WebSocketState.Open)
                {
                    socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None)
                        .GetAwaiter().GetResult();
                }
            }
            catch (Exception)
            {
                // A dying socket is the normal shutdown path; nothing to recover.
            }
            socket.Dispose();
            socket = null;
        }

        /// <summary>Returns responseData for a successful request, or null.</summary>
        public Dictionary<string, object> Request(string requestType, Dictionary<string, object> requestData)
        {
            if (!Connected) return null;
            string requestId = (++nextRequestId).ToString();
            Dictionary<string, object> payload = new Dictionary<string, object>();
            payload["requestType"] = requestType;
            payload["requestId"] = requestId;
            payload["requestData"] = requestData ?? new Dictionary<string, object>();
            Send(Envelope(6, payload));

            for (int i = 0; i < 8; i++)
            {
                Dictionary<string, object> message = Read();
                if (message == null) return null;
                if (Convert.ToInt32(message["op"]) != 7) continue;
                Dictionary<string, object> data = message["d"] as Dictionary<string, object>;
                if (data == null) continue;
                if ((string)data["requestId"] != requestId) continue;
                Dictionary<string, object> status = data["requestStatus"] as Dictionary<string, object>;
                if (status == null || !Convert.ToBoolean(status["result"])) return null;
                return data.ContainsKey("responseData")
                    ? data["responseData"] as Dictionary<string, object>
                    : new Dictionary<string, object>();
            }
            return null;
        }

        private static Dictionary<string, object> Envelope(int op, Dictionary<string, object> data)
        {
            Dictionary<string, object> message = new Dictionary<string, object>();
            message["op"] = op;
            message["d"] = data;
            return message;
        }

        private void Send(Dictionary<string, object> message)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(Json.Serialize(message));
            socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None)
                .GetAwaiter().GetResult();
        }

        private readonly byte[] buffer = new byte[65536];

        private Dictionary<string, object> Read()
        {
            MemoryStream payload = new MemoryStream();
            while (true)
            {
                WebSocketReceiveResult result = socket
                    .ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None)
                    .GetAwaiter().GetResult();
                if (result.MessageType == WebSocketMessageType.Close) return null;
                payload.Write(buffer, 0, result.Count);
                if (result.EndOfMessage) break;
            }
            return Json.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(payload.ToArray()));
        }

        private static string Sha256B64(string value)
        {
            using (SHA256 sha = SHA256.Create())
            {
                return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(value)));
            }
        }
    }

    /// <summary>Tray host that owns the overlay windows, the keys and the OBS poller.</summary>
    internal sealed class App : ApplicationContext
    {
        private const string ObsWebsocketConfig =
            @"obs-studio\plugin_config\obs-websocket\config.json";

        private static readonly Color Amber = Color.FromArgb(255, 176, 32);

        private enum Command { None, Start, Stop, Pause, Resume }

        private readonly Settings settings;
        private readonly string settingsPath;
        private readonly Rectangle screen;
        private readonly int cropSide;
        private readonly int cropLeft;
        private readonly List<OverlayForm> strips = new List<OverlayForm>();
        private readonly List<OverlayForm> edges = new List<OverlayForm>();
        private readonly List<OverlayForm> box = new List<OverlayForm>();
        private readonly NotifyIcon tray;
        private readonly ToolStripMenuItem showItem;
        private readonly ToolStripMenuItem startupItem;
        private readonly BadgeForm badge;
        private readonly List<HotkeyWindow> keys = new List<HotkeyWindow>();
        private readonly ObsLink obs = new ObsLink();
        private readonly Thread poller;
        private readonly Form invoker = new OverlayForm();
        private readonly System.Windows.Forms.Timer frameTimer = new System.Windows.Forms.Timer();
        private volatile bool running = true;
        private volatile bool toggleRequested;
        private volatile string recordFolder;
        private int pendingCommand; // a Command, handed from the UI thread to the poller
        private bool visible;
        private Rectangle cameraRect;
        private bool cameraRectKnown;
        private string lastTip;
        private readonly TrayGlyph trayIcon = new TrayGlyph();
        private RecState trayState = RecState.Idle;

        // Last OBS state the poller reported (UI thread only).
        private string modeLabel = "NO OBS";
        private RecState rec = RecState.Idle;
        private long elapsedMs;
        private int elapsedAt;

        // A pending "press again" prompt (UI thread only).
        private Command confirming = Command.None;
        private int confirmUntil;

        public App(Settings settings, string settingsPath, List<string> problems)
        {
            this.settings = settings;
            this.settingsPath = settingsPath;
            Rectangle bounds = Screen.PrimaryScreen.Bounds;
            screen = bounds;
            int wide = (int)Math.Round(bounds.Height * 16.0 / 9.0);
            cropSide = settings.Frame == "full" ? 0 : Math.Max(0, (bounds.Width - wide) / 2);
            cropLeft = bounds.Left + cropSide;

            IntPtr unused = invoker.Handle;
            if (unused == IntPtr.Zero) throw new InvalidOperationException("no message handle");

            if (cropSide > 0)
            {
                BuildStrip(bounds.Left, cropSide);
                BuildStrip(bounds.Right - cropSide, cropSide);
                BuildEdge(bounds.Left + cropSide - 8);
                BuildEdge(bounds.Right - cropSide + 6);
            }
            for (int i = 0; i < 4; i++)
            {
                OverlayForm outline = NewWindow(settings.BoxAlpha);
                outline.BackColor = settings.LineColor;
                box.Add(outline);
            }

            badge = new BadgeForm(new Point(bounds.Left + 20, bounds.Top + 20));

            AddKey(0x5F3A, settings.KeyFrame, delegate { SetVisible(!visible); });
            AddKey(0x5F3B, settings.KeyCamera, delegate { toggleRequested = true; });
            AddKey(0x5F3C, settings.KeyRecord, delegate { OnRecordKey(); });
            AddKey(0x5F3D, settings.KeyPause, delegate { OnPauseKey(); });
            AddKey(0x5F3E, settings.KeyFolder, delegate { OpenRecordings(); });

            ContextMenuStrip menu = new ContextMenuStrip();
            showItem = new ToolStripMenuItem("Show frame", null, delegate { SetVisible(!visible); });
            menu.Items.Add(showItem);
            menu.Items.Add("Open recordings folder", null, delegate { OpenRecordings(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Settings", null, delegate { OpenSettings(); });
            menu.Items.Add("Reload settings", null, delegate { Program.Restart(); ExitThread(); });
            startupItem = new ToolStripMenuItem("Start with Windows", null, delegate { ToggleStartup(); });
            startupItem.Checked = Startup.IsOn();
            menu.Items.Add(startupItem);
            menu.Items.Add(new ToolStripSeparator());
            ToolStripMenuItem about = new ToolStripMenuItem("ShotFrame " + Program.Version);
            about.Enabled = false;
            menu.Items.Add(about);
            menu.Items.Add("Exit", null, delegate { ExitThread(); });

            tray = new NotifyIcon();
            trayIcon.Draw(tray, RecState.Idle);
            SystemEvents.UserPreferenceChanged += delegate { Post(delegate { trayIcon.Draw(tray, rec); }); };
            tray.Text = "ShotFrame";
            tray.ContextMenuStrip = menu;
            tray.Visible = true;
            tray.MouseClick += delegate(object sender, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left) SetVisible(!visible);
            };

            List<string> notes = new List<string>();
            foreach (HotkeyWindow key in keys)
            {
                if (!key.Registered) notes.Add(key.Name + " is used by another app.");
            }
            if (problems.Count > 0) notes.Add("Ignored in settings.ini: " + string.Join(", ", problems.ToArray()));
            if (settings.StartMenu && StartMenu.Ensure(settings.KeyLaunch))
            {
                notes.Add("Added to the Start menu. " + settings.KeyLaunch + " opens it from anywhere.");
            }
            if (notes.Count > 0)
            {
                tray.ShowBalloonTip(8000, "ShotFrame", string.Join("\n", notes.ToArray()), ToolTipIcon.Info);
            }

            // Windows 11 tucks new tray icons into the overflow menu. Ask once for
            // this one to sit on the taskbar; after that the user's choice stands.
            System.Windows.Forms.Timer promote = new System.Windows.Forms.Timer();
            promote.Interval = 2500;
            promote.Tick += delegate
            {
                promote.Stop();
                promote.Dispose();
                if (TrayPin.PromoteOnce(Program.DataFolder))
                {
                    tray.Visible = false;
                    tray.Visible = true;
                }
            };
            promote.Start();

            // Only runs while something moves: the rec pulse, the paused breathing,
            // or a prompt running out. Idle, the overlay does no work between polls.
            // 10 frames a second is smooth enough for slow pulses and costs half of 20.
            frameTimer.Interval = 100;

            System.Windows.Forms.Timer settle = new System.Windows.Forms.Timer();
            settle.Interval = 6000;
            settle.Tick += delegate { settle.Stop(); settle.Dispose(); Program.TrimMemory(); };
            settle.Start();
            frameTimer.Tick += delegate { OnFrame(); };

            Program.ShowRequested += delegate { Post(delegate { SetVisible(true); }); };

            if (settings.LaunchObs) ObsLauncher.StartIfNeeded(settings.ObsArgs);

            SetVisible(settings.StartVisible);
            poller = new Thread(PollLoop);
            poller.IsBackground = true;
            poller.Start();
        }

        private void AddKey(int id, string text, EventHandler pressed)
        {
            KeySpec spec = KeySpec.Parse(text);
            if (spec == null) return; // turned off, or reported as a settings problem
            HotkeyWindow key = new HotkeyWindow(id, spec.Modifiers, spec.VirtualKey);
            key.Name = spec.Text;
            key.Pressed += pressed;
            if (!key.Registered) Diagnostics.Log("key taken: " + spec.Text);
            keys.Add(key);
        }

        // ---- tray ----------------------------------------------------------------------

        private void OpenSettings()
        {
            try
            {
                if (!File.Exists(settingsPath)) File.WriteAllText(settingsPath, Settings.Template);
                System.Diagnostics.Process.Start("notepad.exe", "\"" + settingsPath + "\"");
            }
            catch (Exception error)
            {
                Diagnostics.Log("settings: " + error.Message);
            }
        }

        private void ToggleStartup()
        {
            Startup.Set(!Startup.IsOn());
            startupItem.Checked = Startup.IsOn();
        }

        private void UpdateTip()
        {
            string tip = "ShotFrame · " + modeLabel;
            if (rec == RecState.Recording) tip += " · REC";
            if (rec == RecState.Paused) tip += " · PAUSED";
            if (tip.Length > 63) tip = tip.Substring(0, 63);
            if (tip != lastTip)
            {
                lastTip = tip;
                tray.Text = tip;
            }
            if (rec != trayState)
            {
                trayState = rec;
                trayIcon.Draw(tray, rec);
            }
        }

        /// <summary>Opens the recordings folder in Explorer with the newest video selected.</summary>
        private void OpenRecordings()
        {
            try
            {
                string folder = recordFolder;
                if (string.IsNullOrEmpty(folder))
                {
                    tray.ShowBalloonTip(4000, "ShotFrame", "Waiting for OBS to say where it records.", ToolTipIcon.Info);
                    return;
                }
                folder = folder.Replace('/', '\\');
                if (!Directory.Exists(folder))
                {
                    Diagnostics.Log("open: no folder " + folder);
                    return;
                }
                FileInfo newest = null;
                foreach (FileInfo file in new DirectoryInfo(folder).GetFiles())
                {
                    string ext = file.Extension.ToLowerInvariant();
                    if (ext != ".mkv" && ext != ".mp4" && ext != ".mov" && ext != ".flv" && ext != ".ts" && ext != ".m3u8") continue;
                    if (newest == null || file.LastWriteTime > newest.LastWriteTime) newest = file;
                }
                string args = newest != null
                    ? "/select,\"" + newest.FullName + "\""
                    : "\"" + folder + "\"";
                System.Diagnostics.Process.Start("explorer.exe", args);
            }
            catch (Exception error)
            {
                Diagnostics.Log("open failed: " + error.Message);
            }
        }

        // ---- recording keys ------------------------------------------------------------

        /// <summary>Starts at once. Stopping needs a second press in time.</summary>
        private void OnRecordKey()
        {
            if (modeLabel == "NO OBS") return;
            if (rec == RecState.Idle)
            {
                Send(Command.Start);
                return;
            }
            if (Confirming(Command.Stop))
            {
                Send(Command.Stop);
                return;
            }
            Arm(Command.Stop);
        }

        /// <summary>Resumes at once. Pausing needs a second press in time.</summary>
        private void OnPauseKey()
        {
            if (rec == RecState.Idle) return;
            if (rec == RecState.Paused)
            {
                Send(Command.Resume);
                return;
            }
            if (Confirming(Command.Pause))
            {
                Send(Command.Pause);
                return;
            }
            Arm(Command.Pause);
        }

        private bool Confirming(Command command)
        {
            return confirming == command && Environment.TickCount - confirmUntil < 0;
        }

        private void Arm(Command command)
        {
            confirming = command;
            confirmUntil = Environment.TickCount + settings.ConfirmMs;
            RefreshBadge(true);
        }

        private void Send(Command command)
        {
            confirming = Command.None;
            Interlocked.Exchange(ref pendingCommand, (int)command);
            Diagnostics.Log("key " + command);
            RefreshBadge(true);
        }

        private void OnFrame()
        {
            if (confirming != Command.None && !Confirming(confirming)) confirming = Command.None;
            RefreshBadge(false);
            if (!badge.Animating) frameTimer.Stop();
        }

        // ---- drawing -------------------------------------------------------------------

        private OverlayForm NewWindow(int alpha)
        {
            OverlayForm window = new OverlayForm();
            window.Opacity = alpha / 255.0;
            window.Location = new Point(-200, -200);
            window.Size = new Size(1, 1);
            window.Show();
            if (settings.ExcludeFromCapture) Capture.Exclude(window.Handle);
            window.Hide();
            return window;
        }

        private void BuildStrip(int x, int width)
        {
            OverlayForm strip = NewWindow(settings.Dim);
            strip.Location = new Point(x, screen.Top);
            strip.Size = new Size(width, screen.Height);
            strips.Add(strip);
        }

        private void BuildEdge(int x)
        {
            OverlayForm edge = NewWindow(settings.LineAlpha);
            edge.BackColor = settings.LineColor;
            edge.Location = new Point(x, screen.Top);
            edge.Size = new Size(Math.Max(1, (int)Math.Round(settings.LineWidth)), screen.Height);
            edges.Add(edge);
        }

        private void SetVisible(bool makeVisible)
        {
            if (visible != makeVisible) Diagnostics.Log("guide " + (makeVisible ? "shown" : "hidden"));
            visible = makeVisible;
            showItem.Checked = makeVisible;
            foreach (OverlayForm strip in strips) strip.Visible = makeVisible;
            foreach (OverlayForm edge in edges) edge.Visible = makeVisible;
            RenderCameraBox();
            RefreshBadge(true);
        }

        /// <summary>
        /// Draws the badge from the last OBS state. While recording or paused it stays
        /// on screen even with the guide hidden, so the record state is never out of sight.
        /// </summary>
        private void RefreshBadge(bool force)
        {
            UpdateTip();
            if (!settings.Badge) return;
            BadgeView view = new BadgeView();
            view.Mode = modeLabel;
            view.Camera = cameraRectKnown;
            view.Rec = rec;
            view.ElapsedMs = rec == RecState.Recording
                ? elapsedMs + Math.Max(0, Environment.TickCount - elapsedAt)
                : elapsedMs;
            if (confirming != Command.None && Confirming(confirming))
            {
                view.Prompt = confirming == Command.Stop ? "Press again to stop" : "Press again to pause";
                view.Danger = confirming == Command.Stop;
                view.PromptLeft = (confirmUntil - Environment.TickCount) / (double)settings.ConfirmMs;
            }

            bool show = visible || rec != RecState.Idle || view.Prompt != null;
            if (show)
            {
                bool fresh = !badge.IsHandleCreated;
                badge.SetView(view, force);
                if (fresh && settings.ExcludeFromCapture) Capture.Exclude(badge.Handle);
                if (!badge.Visible) badge.Show();
                if (badge.Animating && !frameTimer.Enabled) frameTimer.Start();
            }
            else if (badge.Visible)
            {
                badge.Hide();
            }
        }

        /// <summary>Paused turns the frame lines amber, so it is hard to miss.</summary>
        private void ColorEdges()
        {
            Color want = rec == RecState.Paused ? Amber : settings.LineColor;
            foreach (OverlayForm edge in edges)
            {
                if (edge.BackColor != want) edge.BackColor = want;
            }
        }

        /// <summary>Shows the camera footprint only when the current scene has a live bubble.</summary>
        private void RenderCameraBox()
        {
            bool show = visible && settings.ShowCameraBox && cameraRectKnown
                && cameraRect.Width > 2 * settings.BoxInset + 2
                && cameraRect.Height > 2 * settings.BoxInset + 2;
            if (!show)
            {
                foreach (OverlayForm edge in box) edge.Visible = false;
                return;
            }
            // The outline sits inside the bubble: the bubble is drawn over the
            // capture, so an inset line is covered in the recording.
            Rectangle inner = cameraRect;
            inner.Inflate(-settings.BoxInset, -settings.BoxInset);
            int thickness = Math.Max(1, (int)Math.Round(settings.BoxWidth));
            Rectangle[] rects = new Rectangle[]
            {
                new Rectangle(inner.Left, inner.Top, inner.Width, thickness),
                new Rectangle(inner.Left, inner.Bottom - thickness, inner.Width, thickness),
                new Rectangle(inner.Left, inner.Top, thickness, inner.Height),
                new Rectangle(inner.Right - thickness, inner.Top, thickness, inner.Height),
            };
            for (int i = 0; i < box.Count; i++)
            {
                box[i].Location = rects[i].Location;
                box[i].Size = rects[i].Size;
                box[i].Visible = true;
            }
        }

        private void ApplyState(Rectangle? rect, string label, RecState state, long durationMs)
        {
            bool rectChanged = cameraRectKnown != rect.HasValue || (rect.HasValue && cameraRect != rect.Value);
            cameraRectKnown = rect.HasValue;
            if (rect.HasValue) cameraRect = rect.Value;
            if (rectChanged) RenderCameraBox();

            modeLabel = label;
            rec = state;
            elapsedMs = durationMs;
            elapsedAt = Environment.TickCount;
            if (rec == RecState.Idle && confirming != Command.None) confirming = Command.None;
            ColorEdges();
            RefreshBadge(false);
        }

        // ---- OBS -----------------------------------------------------------------------

        private void PollLoop()
        {
            int port = settings.ObsPort > 0 ? settings.ObsPort : ReadPort();
            string password = settings.ObsPassword ?? ReadPassword();
            int baseWidth = 1920;
            int baseHeight = 1080;
            int cropWidth = screen.Width - 2 * cropSide;
            int cropHeight = screen.Height;
            string lastTrace = null;
            string lastError = null;
            string itemsScene = null;
            Dictionary<string, object> items = null;
            int itemsAt = 0;

            Diagnostics.Log("start " + Program.Version + " port=" + port + " frame=" + settings.Frame
                + " crop=" + cropSide + " screen=" + screen.Width + "x" + screen.Height);

            while (running)
            {
                try
                {
                    if (!obs.Connected)
                    {
                        if (!obs.Connect(settings.ObsHost, port, password))
                        {
                            Report(null, "NO OBS", RecState.Idle, 0);
                            Thread.Sleep(2000);
                            continue;
                        }
                        // Canvas size and output folder only change in OBS settings;
                        // read them once per connection.
                        Dictionary<string, object> video = obs.Request("GetVideoSettings", null);
                        if (video != null)
                        {
                            baseWidth = Convert.ToInt32(video["baseWidth"]);
                            baseHeight = Convert.ToInt32(video["baseHeight"]);
                        }
                        Dictionary<string, object> folder = obs.Request("GetRecordDirectory", null);
                        if (folder != null && folder.ContainsKey("recordDirectory"))
                        {
                            recordFolder = (string)folder["recordDirectory"];
                        }
                        itemsScene = null;
                        lastError = null;
                        Diagnostics.Log("connected");
                    }

                    RunCommand((Command)Interlocked.Exchange(ref pendingCommand, (int)Command.None));

                    Dictionary<string, object> current = obs.Request("GetCurrentProgramScene", null);
                    if (current == null)
                    {
                        Report(null, "NO OBS", RecState.Idle, 0);
                        obs.Close();
                        Thread.Sleep(1000);
                        continue;
                    }
                    string sceneName = (string)current["currentProgramSceneName"];

                    if (toggleRequested)
                    {
                        toggleRequested = false;
                        PerformCameraToggle(sceneName);
                        itemsScene = null;
                    }

                    // Scene items change only on a scene switch or a camera toggle, so
                    // re-read them then, and otherwise once a second as a safety net.
                    if (sceneName != itemsScene || Environment.TickCount - itemsAt > 1000)
                    {
                        Dictionary<string, object> sceneData = new Dictionary<string, object>();
                        sceneData["sceneName"] = sceneName;
                        items = obs.Request("GetSceneItemList", sceneData);
                        itemsScene = sceneName;
                        itemsAt = Environment.TickCount;
                    }
                    Rectangle? rect = FindCameraRect(items, baseWidth, baseHeight, cropWidth, cropHeight);

                    Dictionary<string, object> record = obs.Request("GetRecordStatus", null);
                    RecState state = RecState.Idle;
                    long duration = 0;
                    if (record != null && record.ContainsKey("outputActive") && Convert.ToBoolean(record["outputActive"]))
                    {
                        bool paused = record.ContainsKey("outputPaused") && Convert.ToBoolean(record["outputPaused"]);
                        state = paused ? RecState.Paused : RecState.Recording;
                        if (record.ContainsKey("outputDuration")) duration = Convert.ToInt64(record["outputDuration"]);
                    }

                    string trace = sceneName + (rect.HasValue ? " camera" : " no-camera")
                        + (state == RecState.Recording ? " rec" : state == RecState.Paused ? " paused" : string.Empty);
                    if (trace != lastTrace)
                    {
                        Diagnostics.Log(trace);
                        lastTrace = trace;
                    }

                    Report(rect, SceneLabel(sceneName), state, duration);
                    Thread.Sleep(settings.PollMs);
                }
                catch (Exception error)
                {
                    // OBS closed: this repeats every two seconds, so log it once.
                    if (error.Message != lastError) Diagnostics.Log("obs: " + error.Message);
                    lastError = error.Message;
                    Report(null, "NO OBS", RecState.Idle, 0);
                    obs.Close();
                    Thread.Sleep(2000);
                }
            }
        }

        private void RunCommand(Command command)
        {
            string request = null;
            switch (command)
            {
                case Command.Start: request = "StartRecord"; break;
                case Command.Stop: request = "StopRecord"; break;
                case Command.Pause: request = "PauseRecord"; break;
                case Command.Resume: request = "ResumeRecord"; break;
            }
            if (request == null) return;
            Dictionary<string, object> result = obs.Request(request, null);
            Diagnostics.Log(request + (result == null ? " refused" : " ok"));
        }


        /// <summary>One scene item the camera toggle drives.</summary>
        private sealed class ItemRef
        {
            public string Scene;
            public int Id;
            public bool IsCamera;
        }

        /// <summary>
        /// Flips the camera bubble in every scene where the camera is a bubble (a
        /// full-frame camera scene such as the face shot is left alone), taking the
        /// new state from the current scene. OBS only offers separate show and hide
        /// bindings, so the toggle is driven from here over obs-websocket.
        /// </summary>
        private void PerformCameraToggle(string currentScene)
        {
            Dictionary<string, object> video = obs.Request("GetVideoSettings", null);
            int baseWidth = video != null ? Convert.ToInt32(video["baseWidth"]) : 1920;

            Dictionary<string, object> sceneList = obs.Request("GetSceneList", null);
            if (sceneList == null)
            {
                Diagnostics.Log("toggle: no scene list");
                return;
            }
            System.Collections.IList scenes = sceneList["scenes"] as System.Collections.IList;
            if (scenes == null) return;

            List<ItemRef> targets = new List<ItemRef>();
            List<string> bubbleScenes = new List<string>();
            bool? currentState = null;
            string referenceScene = null;

            foreach (object entry in scenes)
            {
                Dictionary<string, object> scene = entry as Dictionary<string, object>;
                if (scene == null) continue;
                string name = (string)scene["sceneName"];
                Dictionary<string, object> sceneData = new Dictionary<string, object>();
                sceneData["sceneName"] = name;
                Dictionary<string, object> items = obs.Request("GetSceneItemList", sceneData);
                if (items == null) continue;
                System.Collections.IList list = items["sceneItems"] as System.Collections.IList;
                if (list == null) continue;

                bool isBubble = false;
                bool cameraEnabled = false;
                List<ItemRef> sceneItems = new List<ItemRef>();

                foreach (object itemEntry in list)
                {
                    Dictionary<string, object> item = itemEntry as Dictionary<string, object>;
                    if (item == null) continue;
                    string sourceName = (string)item["sourceName"];
                    bool isCamera = sourceName == settings.CameraSource;
                    bool isEdge = (settings.CameraExtras.Length > 0 && sourceName.StartsWith(settings.CameraExtras, StringComparison.Ordinal));
                    if (!isCamera && !isEdge) continue;

                    if (isCamera)
                    {
                        Dictionary<string, object> transform = item["sceneItemTransform"] as Dictionary<string, object>;
                        double drawnWidth = transform == null ? 0 : DrawnSize(transform)[0];
                        isBubble = transform != null && drawnWidth < baseWidth * 0.95;
                        cameraEnabled = Convert.ToBoolean(item["sceneItemEnabled"]);
                    }

                    ItemRef target = new ItemRef();
                    target.Scene = name;
                    target.Id = Convert.ToInt32(item["sceneItemId"]);
                    target.IsCamera = isCamera;
                    sceneItems.Add(target);
                }

                if (!isBubble) continue; // full-frame camera scene stays as it is
                if (name == currentScene) currentState = cameraEnabled;
                bubbleScenes.Add(name);
                targets.AddRange(sceneItems);
            }

            if (targets.Count == 0)
            {
                Diagnostics.Log("toggle: no camera bubble to toggle");
                return;
            }

            // Without a bubble in the current scene (say the face shot), fall back
            // to the first bubble scene so the key still means something.
            if (!currentState.HasValue)
            {
                referenceScene = bubbleScenes[0];
                Dictionary<string, object> data = new Dictionary<string, object>();
                data["sceneName"] = referenceScene;
                Dictionary<string, object> items = obs.Request("GetSceneItemList", data);
                System.Collections.IList list = items != null ? items["sceneItems"] as System.Collections.IList : null;
                if (list != null)
                {
                    foreach (object itemEntry in list)
                    {
                        Dictionary<string, object> item = itemEntry as Dictionary<string, object>;
                        if (item == null || (string)item["sourceName"] != settings.CameraSource) continue;
                        currentState = Convert.ToBoolean(item["sceneItemEnabled"]);
                        break;
                    }
                }
            }
            if (!currentState.HasValue) return;

            bool enable = !currentState.Value;
            foreach (ItemRef target in targets)
            {
                Dictionary<string, object> change = new Dictionary<string, object>();
                change["sceneName"] = target.Scene;
                change["sceneItemId"] = target.Id;
                change["sceneItemEnabled"] = enable;
                obs.Request("SetSceneItemEnabled", change);
            }
            Diagnostics.Log(
                "toggle: camera " + (enable ? "on" : "off") + " in " + targets.Count
                + " items (" + string.Join(", ", bubbleScenes.ToArray()) + ")");
        }

        /// <summary>Width and height an item actually draws, honouring its bounds.</summary>
        private static double[] DrawnSize(Dictionary<string, object> transform)
        {
            string boundsType = transform.ContainsKey("boundsType")
                ? (string)transform["boundsType"]
                : "OBS_BOUNDS_NONE";
            if (boundsType != "OBS_BOUNDS_NONE")
            {
                return new double[]
                {
                    Convert.ToDouble(transform["boundsWidth"]),
                    Convert.ToDouble(transform["boundsHeight"]),
                };
            }
            return new double[]
            {
                Convert.ToDouble(transform["width"]) * Convert.ToDouble(transform["scaleX"]),
                Convert.ToDouble(transform["height"]) * Convert.ToDouble(transform["scaleY"]),
            };
        }

        /// <summary>Turns a scene name into the badge label: "1 - Slides" becomes "SLIDES".</summary>
        private static string SceneLabel(string sceneName)
        {
            if (string.IsNullOrEmpty(sceneName)) return "NO OBS";
            int dash = sceneName.IndexOf(" - ", StringComparison.Ordinal);
            string bare = dash >= 0 ? sceneName.Substring(dash + 3) : sceneName;
            return bare.ToUpperInvariant();
        }

        private Rectangle? FindCameraRect(
            Dictionary<string, object> items, int baseWidth, int baseHeight, int cropWidth, int cropHeight)
        {
            if (items == null || !items.ContainsKey("sceneItems")) return null;
            System.Collections.IList sceneItems = items["sceneItems"] as System.Collections.IList;
            if (sceneItems == null) return null;
            foreach (object entry in sceneItems)
            {
                Dictionary<string, object> sceneItem = entry as Dictionary<string, object>;
                if (sceneItem == null) continue;
                if ((string)sceneItem["sourceName"] != settings.CameraSource) continue;
                if (!Convert.ToBoolean(sceneItem["sceneItemEnabled"])) return null;
                Dictionary<string, object> transform = sceneItem["sceneItemTransform"] as Dictionary<string, object>;
                if (transform == null) return null;

                double x = Convert.ToDouble(transform["positionX"]);
                double y = Convert.ToDouble(transform["positionY"]);
                double[] drawn = DrawnSize(transform);
                double w = drawn[0];
                double h = drawn[1];
                if (w >= baseWidth * 0.95) return null; // full-frame camera: no bubble to outline

                double scaleX = (double)cropWidth / baseWidth;
                double scaleY = (double)cropHeight / baseHeight;
                return new Rectangle(
                    cropLeft + (int)Math.Round(x * scaleX),
                    screen.Top + (int)Math.Round(y * scaleY),
                    Math.Max(1, (int)Math.Round(w * scaleX)),
                    Math.Max(1, (int)Math.Round(h * scaleY)));
            }
            return null;
        }



        private void Report(Rectangle? rect, string label, RecState state, long durationMs)
        {
            Post(delegate { ApplyState(rect, label, state, durationMs); });
        }

        private void Post(Action action)
        {
            try
            {
                invoker.BeginInvoke(action);
            }
            catch (Exception)
            {
                // The message loop is gone when the app is closing.
            }
        }

        private static Dictionary<string, object> ReadObsConfig()
        {
            string path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                ObsWebsocketConfig);
            if (!File.Exists(path)) return null;
            try
            {
                return new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(path));
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static int ReadPort()
        {
            Dictionary<string, object> config = ReadObsConfig();
            if (config == null || !config.ContainsKey("server_port")) return 4455;
            return Convert.ToInt32(config["server_port"]);
        }

        private static string ReadPassword()
        {
            Dictionary<string, object> config = ReadObsConfig();
            if (config == null || !config.ContainsKey("server_password")) return string.Empty;
            bool auth = !config.ContainsKey("auth_required") || Convert.ToBoolean(config["auth_required"]);
            return auth ? (string)config["server_password"] : string.Empty;
        }

        protected override void ExitThreadCore()
        {
            running = false;
            frameTimer.Stop();
            obs.Close();
            foreach (HotkeyWindow key in keys) key.Dispose();
            tray.Visible = false;
            tray.Dispose();
            base.ExitThreadCore();
        }
    }

    /// <summary>
    /// The tray icon, drawn at run time in the thin-line style of the Windows 11 tray:
    /// an outline frame with a dot. The dot turns red while recording and becomes two
    /// amber bars when paused. Lines are white on a dark taskbar, black on a light one.
    /// </summary>
    internal sealed class TrayGlyph
    {
        private IntPtr handle = IntPtr.Zero;

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr icon);

        private static bool LightTaskbar()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    object v = key == null ? null : key.GetValue("SystemUsesLightTheme");
                    return v is int && (int)v == 1;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static Bitmap Render(int size, RecState state, bool light)
        {
            Bitmap bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);
                float u = size / 16f;
                Color ink = light ? Color.FromArgb(28, 28, 28) : Color.White;

                // Frame: a 16:10-ish rounded rectangle, line weight like the system icons.
                RectangleF r = new RectangleF(1.5f * u, 3.25f * u, 13f * u, 9.5f * u);
                float d = 3.2f * u;
                using (System.Drawing.Drawing2D.GraphicsPath path = new System.Drawing.Drawing2D.GraphicsPath())
                using (Pen pen = new Pen(ink, 1.15f * u))
                {
                    path.AddArc(r.Left, r.Top, d, d, 180, 90);
                    path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
                    path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
                    path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
                    path.CloseFigure();
                    g.DrawPath(pen, path);
                }

                float cx = 8f * u, cy = 8f * u;
                if (state == RecState.Paused)
                {
                    using (SolidBrush b = new SolidBrush(Color.FromArgb(255, 176, 32)))
                    {
                        g.FillRectangle(b, cx - 2.4f * u, cy - 2.4f * u, 1.7f * u, 4.8f * u);
                        g.FillRectangle(b, cx + 0.7f * u, cy - 2.4f * u, 1.7f * u, 4.8f * u);
                    }
                }
                else
                {
                    bool recording = state == RecState.Recording;
                    float rad = (recording ? 2.7f : 1.9f) * u;
                    using (SolidBrush b = new SolidBrush(recording ? Color.FromArgb(255, 69, 58) : ink))
                    {
                        g.FillEllipse(b, cx - rad, cy - rad, 2 * rad, 2 * rad);
                    }
                }
            }
            return bmp;
        }

        public void Draw(NotifyIcon tray, RecState state)
        {
            int size = SystemInformation.SmallIconSize.Width;
            using (Bitmap bmp = Render(size, state, LightTaskbar()))
            {
                IntPtr next = bmp.GetHicon();
                tray.Icon = Icon.FromHandle(next);
                if (handle != IntPtr.Zero) DestroyIcon(handle);
                handle = next;
            }
        }
    }

    /// <summary>The "Start with Windows" switch: a value under HKCU\...\Run.</summary>
    internal static class Startup
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        public static bool IsOn()
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey))
            {
                return key != null && key.GetValue("ShotFrame") != null;
            }
        }

        public static void Set(bool on)
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) key.SetValue("ShotFrame", "\"" + Application.ExecutablePath + "\"");
                else key.DeleteValue("ShotFrame", false);
            }
        }
    }

    /// <summary>A Start menu shortcut, with a shortcut key that opens ShotFrame from anywhere.</summary>
    internal static class StartMenu
    {
        public static string LinkPath
        {
            get
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "ShotFrame.lnk");
            }
        }

        /// <summary>Creates or repairs the shortcut. True when it was newly made.</summary>
        public static bool Ensure(string hotkey)
        {
            try
            {
                string exe = Application.ExecutablePath;
                bool existed = File.Exists(LinkPath);
                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                object shell = Activator.CreateInstance(shellType);
                object link = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { LinkPath });
                Type linkType = link.GetType();
                string target = (string)linkType.InvokeMember("TargetPath", BindingFlags.GetProperty, null, link, null);
                string keyNow = (string)linkType.InvokeMember("Hotkey", BindingFlags.GetProperty, null, link, null);
                string want = KeySpec.Parse(hotkey) != null ? hotkey : string.Empty;
                if (existed && string.Equals(target, exe, StringComparison.OrdinalIgnoreCase)
                    && SameKey(keyNow, want)) return false;

                linkType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, link, new object[] { exe });
                linkType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, link, new object[] { Path.GetDirectoryName(exe) });
                linkType.InvokeMember("Description", BindingFlags.SetProperty, null, link, new object[] { "Recording overlay for OBS" });
                linkType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, link, new object[] { exe + ",0" });
                linkType.InvokeMember("Hotkey", BindingFlags.SetProperty, null, link, new object[] { want });
                linkType.InvokeMember("Save", BindingFlags.InvokeMethod, null, link, null);
                Diagnostics.Log("start menu shortcut " + (existed ? "updated" : "made") + " key=" + want);
                return !existed;
            }
            catch (Exception error)
            {
                Diagnostics.Log("start menu: " + error.Message);
                return false;
            }
        }

        private static bool SameKey(string a, string b)
        {
            KeySpec x = KeySpec.Parse((a ?? string.Empty).Replace("CTRL", "Ctrl").Replace("ALT", "Alt").Replace("SHIFT", "Shift"));
            KeySpec y = KeySpec.Parse(b);
            if (x == null || y == null) return x == null && y == null;
            return x.Modifiers == y.Modifiers && x.VirtualKey == y.VirtualKey;
        }
    }

    /// <summary>
    /// Windows 11 keeps its tray icon choices under HKCU\Control Panel\NotifyIconSettings,
    /// one subkey per icon. IsPromoted = 1 puts the icon on the taskbar instead of the
    /// overflow menu. ShotFrame sets it once; later the user's own choice stands.
    /// </summary>
    internal static class TrayPin
    {
        public static bool PromoteOnce(string dataFolder)
        {
            string marker = Path.Combine(dataFolder, "tray-pinned");
            if (File.Exists(marker)) return false;
            try
            {
                using (RegistryKey root = Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings", true))
                {
                    if (root == null) return false; // Windows 10: icons show by default rules
                    string exe = Application.ExecutablePath;
                    foreach (string name in root.GetSubKeyNames())
                    {
                        using (RegistryKey icon = root.OpenSubKey(name, true))
                        {
                            if (icon == null) continue;
                            string path = Resolve(icon.GetValue("ExecutablePath") as string);
                            if (path == null || !string.Equals(path, exe, StringComparison.OrdinalIgnoreCase)) continue;
                            icon.SetValue("IsPromoted", 1, RegistryValueKind.DWord);
                            File.WriteAllText(marker, DateTime.Now.ToString("s"));
                            Diagnostics.Log("tray icon pinned to the taskbar");
                            return true;
                        }
                    }
                }
            }
            catch (Exception error)
            {
                Diagnostics.Log("tray pin: " + error.Message);
            }
            return false;
        }

        [DllImport("shell32.dll")]
        private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, out IntPtr path);

        /// <summary>Windows may store a path as {known-folder-guid} plus the rest; turn it into a real path.</summary>
        private static string Resolve(string stored)
        {
            if (stored == null || !stored.StartsWith("{")) return stored;
            int close = stored.IndexOf('}');
            if (close < 0) return stored;
            try
            {
                Guid id = new Guid(stored.Substring(0, close + 1));
                IntPtr raw;
                if (SHGetKnownFolderPath(id, 0, IntPtr.Zero, out raw) != 0) return stored;
                string root = Marshal.PtrToStringUni(raw);
                Marshal.FreeCoTaskMem(raw);
                return root + stored.Substring(close + 1);
            }
            catch (Exception)
            {
                return stored;
            }
        }
    }

    /// <summary>Starts OBS when it is not running, from where its installer put it.</summary>
    internal static class ObsLauncher
    {
        public static void StartIfNeeded(string args)
        {
            try
            {
                if (System.Diagnostics.Process.GetProcessesByName("obs64").Length > 0) return;
                if (System.Diagnostics.Process.GetProcessesByName("obs32").Length > 0) return;
                string exe = Find();
                if (exe == null)
                {
                    Diagnostics.Log("obs: not installed where expected");
                    return;
                }
                System.Diagnostics.ProcessStartInfo info = new System.Diagnostics.ProcessStartInfo(exe, args);
                info.WorkingDirectory = Path.GetDirectoryName(exe); // OBS needs its own folder as cwd
                info.UseShellExecute = true;
                System.Diagnostics.Process.Start(info);
                Diagnostics.Log("obs: started");
            }
            catch (Exception error)
            {
                Diagnostics.Log("obs: could not start: " + error.Message);
            }
        }

        private static string Find()
        {
            foreach (RegistryView view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using (RegistryKey hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view))
                    using (RegistryKey key = hive.OpenSubKey(@"SOFTWARE\OBS Studio"))
                    {
                        string dir = key == null ? null : key.GetValue(null) as string;
                        if (dir != null)
                        {
                            string exe = Path.Combine(dir, @"bin\64bit\obs64.exe");
                            if (File.Exists(exe)) return exe;
                        }
                    }
                }
                catch (Exception)
                {
                    // Try the next place.
                }
            }
            string fallback = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"obs-studio\bin\64bit\obs64.exe");
            return File.Exists(fallback) ? fallback : null;
        }
    }

    /// <summary>Short trace in the data folder, so a problem can be reported.</summary>
    internal static class Diagnostics
    {
        private static readonly object Gate = new object();
        public static string LogPath;

        public static void Start(string folder)
        {
            LogPath = Path.Combine(folder, "shotframe.log");
            try
            {
                FileInfo file = new FileInfo(LogPath);
                if (file.Exists && file.Length > 512 * 1024)
                {
                    string old = LogPath + ".old";
                    if (File.Exists(old)) File.Delete(old);
                    File.Move(LogPath, old);
                }
            }
            catch (Exception)
            {
                // A log that cannot rotate just keeps growing a little.
            }
        }

        public static void Log(string message)
        {
            if (LogPath == null) return;
            try
            {
                lock (Gate)
                {
                    File.AppendAllText(LogPath,
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + message + Environment.NewLine);
                }
            }
            catch (Exception)
            {
                // The log must never take the overlay down.
            }
        }
    }

    internal static class Program
    {
        public static string Version
        {
            get
            {
                object[] a = typeof(Program).Assembly.GetCustomAttributes(typeof(AssemblyInformationalVersionAttribute), false);
                return a.Length > 0 ? ((AssemblyInformationalVersionAttribute)a[0]).InformationalVersion : "0.0.0";
            }
        }

        public static string DataFolder;
        public static event EventHandler ShowRequested;
        private static bool restart;

        public static void Restart() { restart = true; }

        [DllImport("kernel32.dll")]
        private static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr min, IntPtr max);

        /// <summary>Hands start-up memory back to Windows once the app has settled.</summary>
        public static void TrimMemory()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            SetProcessWorkingSetSize(System.Diagnostics.Process.GetCurrentProcess().Handle, (IntPtr)(-1), (IntPtr)(-1));
        }

        [STAThread]
        private static int Main(string[] args)
        {
            // ShotFrame.exe --render <folder>: write each badge state to a PNG and exit.
            if (args.Length == 2 && args[0] == "--render")
            {
                RenderSamples(args[1]);
                return 0;
            }

            // Settings live next to the exe when a settings.ini is there (portable),
            // else in %APPDATA%\ShotFrame. --config <folder> overrides both.
            string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
            string folder = File.Exists(Path.Combine(exeDir, "settings.ini"))
                ? exeDir
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ShotFrame");
            for (int i = 0; i + 1 < args.Length; i++)
            {
                if (args[i] == "--config") folder = Path.GetFullPath(args[i + 1]);
                if (args[i] == "--wait")
                {
                    int pid;
                    if (int.TryParse(args[i + 1], out pid))
                    {
                        try { System.Diagnostics.Process.GetProcessById(pid).WaitForExit(10000); }
                        catch (Exception) { /* already gone */ }
                    }
                }
            }
            Directory.CreateDirectory(folder);
            DataFolder = folder;
            Diagnostics.Start(folder);

            bool created;
            using (Mutex single = new Mutex(true, "ShotFrame.SingleInstance", out created))
            using (EventWaitHandle show = new EventWaitHandle(false, EventResetMode.AutoReset, "ShotFrame.Show"))
            {
                if (!created)
                {
                    // Already running: opening it again shows the frame.
                    show.Set();
                    return 0;
                }

                SetProcessDPIAware();
                Application.EnableVisualStyles();
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e)
                {
                    Diagnostics.Log("error: " + e.Exception);
                };

                Thread listener = new Thread(delegate()
                {
                    try
                    {
                        while (true)
                        {
                            show.WaitOne();
                            EventHandler handler = ShowRequested;
                            if (handler != null) handler(null, EventArgs.Empty);
                        }
                    }
                    catch (Exception)
                    {
                        // The handle closes as the app exits.
                    }
                });
                listener.IsBackground = true;
                listener.Start();

                try
                {
                    string path = Path.Combine(folder, "settings.ini");
                    if (!File.Exists(path)) File.WriteAllText(path, Settings.Template);
                    List<string> problems = new List<string>();
                    Settings settings = Settings.Load(path, problems);
                    Application.Run(new App(settings, path, problems));
                }
                catch (Exception error)
                {
                    Diagnostics.Log("fatal: " + error);
                    MessageBox.Show("ShotFrame stopped:\n\n" + error.Message + "\n\nDetails are in " + Diagnostics.LogPath,
                        "ShotFrame", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return 1;
                }
                finally
                {
                    single.ReleaseMutex();
                }
            }

            if (restart)
            {
                string again = "--wait " + System.Diagnostics.Process.GetCurrentProcess().Id;
                for (int i = 0; i + 1 < args.Length; i++)
                {
                    if (args[i] == "--config") again += " --config \"" + args[i + 1] + "\"";
                }
                System.Diagnostics.Process.Start(Application.ExecutablePath, again);
            }
            return 0;
        }

        private static void RenderSamples(string folder)
        {
            Directory.CreateDirectory(folder);
            BadgeView[] views =
            {
                new BadgeView { Mode = "NO OBS" },
                new BadgeView { Mode = "SLIDES", Camera = true },
                new BadgeView { Mode = "SLIDES", Camera = true, Rec = RecState.Recording, ElapsedMs = 754000 },
                new BadgeView { Mode = "DESKTOP", Rec = RecState.Paused, ElapsedMs = 813000 },
                new BadgeView { Mode = "SLIDES", Rec = RecState.Recording, ElapsedMs = 60000, Prompt = "Press again to stop", Danger = true, PromptLeft = 0.6 },
                new BadgeView { Mode = "SLIDES", Rec = RecState.Recording, ElapsedMs = 60000, Prompt = "Press again to pause", PromptLeft = 0.3 },
            };
            RecState[] states = { RecState.Idle, RecState.Recording, RecState.Paused };
            foreach (RecState state in states)
            {
                foreach (int size in new[] { 16, 24, 32 })
                {
                    foreach (bool light in new[] { false, true })
                    {
                        using (Bitmap icon = TrayGlyph.Render(size, state, light))
                        {
                            icon.Save(Path.Combine(folder, "tray-" + state.ToString().ToLowerInvariant() + "-" + size
                                + (light ? "-light" : "-dark") + ".png"), System.Drawing.Imaging.ImageFormat.Png);
                        }
                    }
                }
            }
            string[] names = { "no-obs", "idle", "rec", "paused", "confirm-stop", "confirm-pause" };
            for (int i = 0; i < views.Length; i++)
            {
                using (Bitmap frame = BadgeForm.Draw(views[i], 0.4))
                {
                    frame.Save(Path.Combine(folder, "badge-" + names[i] + ".png"), System.Drawing.Imaging.ImageFormat.Png);
                }
            }
        }

        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();
    }
}
