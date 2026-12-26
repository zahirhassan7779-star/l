using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
using GTA;
using GTA.Native;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace CarMusicPlayer
{
    // ------------------------------------------------------------------------------------------
    //  Small DSP helpers (all own code, only decoding + output come from NAudio)
    // ------------------------------------------------------------------------------------------
    internal class Biquad
    {
        private double b0 = 1, b1, b2, a1, a2;
        private double x1, x2, y1, y2;

        public void SetLowPass(double fs, double f, double q)
        {
            double w0 = 2.0 * Math.PI * f / fs;
            double cs = Math.Cos(w0);
            double alpha = Math.Sin(w0) / (2.0 * q);
            double a0 = 1.0 + alpha;
            b0 = ((1.0 - cs) / 2.0) / a0;
            b1 = (1.0 - cs) / a0;
            b2 = ((1.0 - cs) / 2.0) / a0;
            a1 = (-2.0 * cs) / a0;
            a2 = (1.0 - alpha) / a0;
        }

        public void SetLowShelf(double fs, double f, double gainDb)
        {
            double A = Math.Pow(10.0, gainDb / 40.0);
            double w0 = 2.0 * Math.PI * f / fs;
            double cs = Math.Cos(w0);
            double alpha = Math.Sin(w0) / 2.0 * Math.Sqrt(2.0);
            double sq = 2.0 * Math.Sqrt(A) * alpha;
            double a0 = (A + 1) + (A - 1) * cs + sq;
            b0 = (A * ((A + 1) - (A - 1) * cs + sq)) / a0;
            b1 = (2 * A * ((A - 1) - (A + 1) * cs)) / a0;
            b2 = (A * ((A + 1) - (A - 1) * cs - sq)) / a0;
            a1 = (-2 * ((A - 1) + (A + 1) * cs)) / a0;
            a2 = ((A + 1) + (A - 1) * cs - sq) / a0;
        }

        public float Process(float x)
        {
            double y = b0 * x + b1 * x1 + b2 * x2 - a1 * y1 - a2 * y2;
            x2 = x1; x1 = x;
            y2 = y1; y1 = y;
            return (float)y;
        }
    }

    internal class Comb
    {
        private readonly float[] buf;
        private int idx;
        private float store;
        private readonly float feedback, damp;

        public Comb(int size, float feedback, float damp)
        {
            buf = new float[Math.Max(1, size)];
            this.feedback = feedback;
            this.damp = damp;
        }

        public float Process(float input)
        {
            float output = buf[idx];
            store = output * (1f - damp) + store * damp;
            buf[idx] = input + store * feedback;
            if (++idx >= buf.Length) idx = 0;
            return output;
        }
    }

    internal class Allpass
    {
        private readonly float[] buf;
        private int idx;

        public Allpass(int size)
        {
            buf = new float[Math.Max(1, size)];
        }

        public float Process(float input)
        {
            float bufout = buf[idx];
            float output = -input + bufout;
            buf[idx] = input + bufout * 0.5f;
            if (++idx >= buf.Length) idx = 0;
            return output;
        }
    }

    internal class CabinReverb
    {
        private readonly Comb[] combs;
        private readonly Allpass[] allpass;

        public CabinReverb(int sampleRate, int offset)
        {
            // very short delays = small room (car cabin)
            int[] tunings = { 347, 421, 509, 587 };
            combs = new Comb[tunings.Length];
            for (int i = 0; i < tunings.Length; i++)
            {
                int size = (int)((tunings[i] + offset) * (sampleRate / 44100.0));
                combs[i] = new Comb(size, 0.70f, 0.40f);
            }
            allpass = new Allpass[2];
            allpass[0] = new Allpass((int)((113 + offset) * (sampleRate / 44100.0)));
            allpass[1] = new Allpass((int)((41 + offset) * (sampleRate / 44100.0)));
        }

        public float Process(float input)
        {
            float x = input * 0.25f;
            float sum = 0f;
            for (int i = 0; i < combs.Length; i++) sum += combs[i].Process(x);
            for (int i = 0; i < allpass.Length; i++) sum = allpass[i].Process(sum);
            return sum;
        }
    }

    // ------------------------------------------------------------------------------------------
    //  One song: decodes the file, makes it sound like it plays inside a car cabin
    // ------------------------------------------------------------------------------------------
    internal class CabinTrack : ISampleProvider, IDisposable
    {
        private const int Rate = 44100;

        private readonly MediaFoundationReader reader;
        private readonly ISampleProvider source;
        private readonly WaveOutEvent output;
        private readonly WaveFormat format = WaveFormat.CreateIeeeFloatWaveFormat(Rate, 2);

        private readonly Biquad lpL = new Biquad(), lpR = new Biquad();
        private readonly Biquad shL = new Biquad(), shR = new Biquad();
        private readonly CabinReverb revL = new CabinReverb(Rate, 0);
        private readonly CabinReverb revR = new CabinReverb(Rate, 23);

        private float curGain;
        private float appliedCutoff = -1f;

        public volatile float TargetGain;     // 0 = paused (silent, song position is held)
        public volatile float Cutoff = 5200f; // low-pass cut off in Hz
        public volatile float Wet = 0.20f;    // amount of cabin reverb
        public volatile bool Ended;

        public WaveFormat WaveFormat { get { return format; } }

        public CabinTrack(string path)
        {
            reader = new MediaFoundationReader(path);
            ISampleProvider sp = reader.ToSampleProvider();
            if (sp.WaveFormat.Channels == 1)
                sp = new MonoToStereoSampleProvider(sp);
            else if (sp.WaveFormat.Channels > 2)
                sp = new MultiplexingSampleProvider(new ISampleProvider[] { sp }, 2);
            if (sp.WaveFormat.SampleRate != Rate)
                sp = new WdlResamplingSampleProvider(sp, Rate);
            source = sp;

            shL.SetLowShelf(Rate, 130.0, 4.0);
            shR.SetLowShelf(Rate, 130.0, 4.0);

            output = new WaveOutEvent();
            output.DesiredLatency = 140;
            output.Init(new SampleToWaveProvider16(this));
            output.Play();
        }

        public int Read(float[] buffer, int offset, int count)
        {
            if (Ended) return 0;

            float tg = TargetGain;
            if (tg <= 0.0001f && curGain <= 0.0005f)
            {
                // paused: output silence, do not advance the song
                curGain = 0f;
                Array.Clear(buffer, offset, count);
                return count;
            }

            int read = source.Read(buffer, offset, count);
            if (read <= 0)
            {
                Ended = true;
                return 0;
            }

            float cut = Cutoff;
            if (Math.Abs(cut - appliedCutoff) > 1f)
            {
                lpL.SetLowPass(Rate, cut, 0.707);
                lpR.SetLowPass(Rate, cut, 0.707);
                appliedCutoff = cut;
            }
            float wet = Wet;

            for (int i = 0; i + 1 < read; i += 2)
            {
                float l = buffer[offset + i];
                float r = buffer[offset + i + 1];

                // a car cabin blends left and right a little
                float ml = l * 0.78f + r * 0.22f;
                float mr = r * 0.78f + l * 0.22f;

                ml = shL.Process(lpL.Process(ml));
                mr = shR.Process(lpR.Process(mr));

                float mid = (ml + mr) * 0.5f;
                float rl = revL.Process(mid);
                float rr = revR.Process(mid);

                float outL = ml * (1f - wet * 0.4f) + rl * wet;
                float outR = mr * (1f - wet * 0.4f) + rr * wet;

                curGain += (tg - curGain) * 0.0006f;
                outL *= curGain;
                outR *= curGain;

                if (outL > 1f) outL = 1f; else if (outL < -1f) outL = -1f;
                if (outR > 1f) outR = 1f; else if (outR < -1f) outR = -1f;

                buffer[offset + i] = outL;
                buffer[offset + i + 1] = outR;
            }
            return read;
        }

        public void Dispose()
        {
            Ended = true;
            try { output.Stop(); } catch (Exception) { }
            try { output.Dispose(); } catch (Exception) { }
            try { reader.Dispose(); } catch (Exception) { }
        }
    }

    // ------------------------------------------------------------------------------------------
    //  The mod itself
    // ------------------------------------------------------------------------------------------
    public class CarMusicPlayerScript : Script
    {
        private static readonly string BaseDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "scripts", "MusicPlayer");
        private static readonly string SongsDir = Path.Combine(BaseDir, "Songs");
        private static readonly string IniPath = Path.Combine(BaseDir, "MusicPlayer.ini");

        private static readonly string[] IgnoreExt = { ".txt", ".ini", ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".db", ".nfo", ".srt", ".lrc", ".url", ".exe", ".dll" };

        private readonly List<string> songs = new List<string>();
        private CabinTrack track;
        private int current;         // song that plays / will play
        private int cursor;          // menu cursor
        private bool menuOpen;
        private bool powerOn = true;
        private float volume = 0.70f;
        private string status = "";
        private int failCount;
        private int lastSavedTick;
        private bool dirty;

        static CarMusicPlayerScript()
        {
            AppDomain.CurrentDomain.AssemblyResolve += delegate (object s, ResolveEventArgs a)
            {
                try
                {
                    string name = new AssemblyName(a.Name).Name + ".dll";
                    string p = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "scripts", name);
                    if (File.Exists(p)) return Assembly.LoadFrom(p);
                }
                catch (Exception) { }
                return null;
            };
        }

        public CarMusicPlayerScript()
        {
            try { Directory.CreateDirectory(SongsDir); } catch (Exception) { }
            LoadIni();
            ScanSongs(lastSongFromIni);
            Tick += OnTick;
            KeyDown += OnKeyDown;
            Aborted += delegate { StopTrack(); };
            Interval = 0;
        }

        // ---------------------------------------------------------------- files / settings
        private void ScanSongs(string keepName)
        {
            string wanted = keepName;
            if (wanted == null && current >= 0 && current < songs.Count) wanted = songs[current];

            songs.Clear();
            try
            {
                string[] files = Directory.GetFiles(SongsDir, "*", SearchOption.AllDirectories);
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                foreach (string f in files)
                {
                    string ext = Path.GetExtension(f).ToLowerInvariant();
                    if (Array.IndexOf(IgnoreExt, ext) >= 0) continue;
                    songs.Add(f);
                }
            }
            catch (Exception) { }

            current = 0;
            if (wanted != null)
            {
                for (int i = 0; i < songs.Count; i++)
                    if (string.Equals(songs[i], wanted, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(Path.GetFileName(songs[i]), wanted, StringComparison.OrdinalIgnoreCase))
                    { current = i; break; }
            }
        }

        private string lastSongFromIni;

        private void LoadIni()
        {
            try
            {
                if (!File.Exists(IniPath)) { SaveIni(); return; }
                foreach (string raw in File.ReadAllLines(IniPath))
                {
                    int eq = raw.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = raw.Substring(0, eq).Trim();
                    string v = raw.Substring(eq + 1).Trim();
                    if (k == "Volume")
                    {
                        int n;
                        if (int.TryParse(v, out n)) volume = Math.Max(0, Math.Min(100, n)) / 100f;
                    }
                    else if (k == "Power") powerOn = v != "0";
                    else if (k == "LastSong") lastSongFromIni = v;
                }
            }
            catch (Exception) { }
        }

        private void SaveIni()
        {
            try
            {
                Directory.CreateDirectory(BaseDir);
                string last = (current >= 0 && current < songs.Count) ? Path.GetFileName(songs[current]) : (lastSongFromIni ?? "");
                File.WriteAllLines(IniPath, new string[]
                {
                    "; Car Music Player settings (changed from the menu, Shift+O)",
                    "Volume=" + (int)Math.Round(volume * 100f),
                    "Power=" + (powerOn ? "1" : "0"),
                    "LastSong=" + last
                });
            }
            catch (Exception) { }
            dirty = false;
            lastSavedTick = Environment.TickCount;
        }

        // ---------------------------------------------------------------- input
        private void OnKeyDown(object sender, KeyEventArgs e)
        {
            // O = player on/off, Shift+O = menu
            if (e.KeyCode == Keys.O && !e.Alt && !e.Control)
            {
                if (e.Shift) ToggleMenu();
                else TogglePower();
                return;
            }
            if (e.Alt && e.KeyCode == Keys.Right) { ChangeSong(1); return; }
            if (e.Alt && e.KeyCode == Keys.Left) { ChangeSong(-1); return; }

            if (!menuOpen) return;

            int rows = 4 + songs.Count;
            switch (e.KeyCode)
            {
                case Keys.Up:
                    cursor = (cursor - 1 + rows) % rows;
                    break;
                case Keys.Down:
                    cursor = (cursor + 1) % rows;
                    break;
                case Keys.Left:
                    ChangeVolume(-0.05f);
                    break;
                case Keys.Right:
                    ChangeVolume(0.05f);
                    break;
                case Keys.Enter:
                    Activate();
                    break;
                case Keys.Back:
                case Keys.Escape:
                    CloseMenu();
                    break;
            }
        }

        private void TogglePower()
        {
            powerOn = !powerOn;
            if (!powerOn) StopTrack();
            dirty = true;
            GTA.UI.Notification.Show("Music player: " + (powerOn ? "~g~ON" : "~r~OFF"));
        }

        private void ToggleMenu()
        {
            if (menuOpen) { CloseMenu(); return; }
            string keep = (current >= 0 && current < songs.Count) ? songs[current] : lastSongFromIni;
            ScanSongs(keep);
            menuOpen = true;
            cursor = 0;
        }

        private void CloseMenu()
        {
            menuOpen = false;
            SaveIni();
        }

        private void ChangeVolume(float delta)
        {
            volume = Math.Max(0f, Math.Min(1f, volume + delta));
            dirty = true;
        }

        private void Activate()
        {
            if (cursor == 0)
            {
                powerOn = !powerOn;
                if (!powerOn) StopTrack();
                dirty = true;
            }
            else if (cursor == 1)
            {
                // volume row: Enter cycles 0..100 in steps of 10 (Left/Right = fine steps)
                float v = (float)Math.Round(volume * 10f) / 10f + 0.1f;
                volume = v > 1.001f ? 0f : v;
                dirty = true;
            }
            else if (cursor == 2) ChangeSong(-1);
            else if (cursor == 3) ChangeSong(1);
            else
            {
                int i = cursor - 4;
                if (i >= 0 && i < songs.Count)
                {
                    powerOn = true;
                    PlaySongIndex(i);
                }
            }
        }

        private void ChangeSong(int dir)
        {
            if (songs.Count == 0) return;
            powerOn = true;
            int i = (current + dir + songs.Count) % songs.Count;
            PlaySongIndex(i);
        }

        private void PlaySongIndex(int index)
        {
            current = index;
            failCount = 0;
            lastSongFromIni = null;
            StopTrack();       // the Tick starts the new song as soon as all car rules are fine
            dirty = true;
        }

        // ---------------------------------------------------------------- car rules + playback
        private void StopTrack()
        {
            if (track != null)
            {
                try { track.Dispose(); } catch (Exception) { }
                track = null;
            }
        }

        private static bool InPlayableVehicle(out Vehicle veh)
        {
            veh = null;
            Ped p = Game.Player.Character;
            if (p == null || !p.Exists() || !p.IsAlive) return false;
            Vehicle v = p.CurrentVehicle;
            if (v == null || !v.Exists()) return false;
            int cls = Function.Call<int>(Hash.GET_VEHICLE_CLASS, v);
            // bikes, bicycles, boats, helicopters, planes, trains have no cabin
            if (cls == 8 || cls == 13 || cls == 14 || cls == 15 || cls == 16 || cls == 21) return false;
            veh = v;
            return true;
        }

        private static float Openness(Vehicle v)
        {
            // 0 = closed cabin, 1 = wide open (door open / roof down)
            float open = 0f;
            for (int d = 0; d < 4; d++)
            {
                float ang = Function.Call<float>(Hash.GET_VEHICLE_DOOR_ANGLE_RATIO, v, d);
                if (ang > open) open = ang;
            }
            if (Function.Call<bool>(Hash.IS_VEHICLE_A_CONVERTIBLE, v, false))
            {
                int roof = Function.Call<int>(Hash.GET_CONVERTIBLE_ROOF_STATE, v);
                if (roof != 0) open = Math.Max(open, 0.8f);
            }
            if (open > 1f) open = 1f;
            return open;
        }

        private void OnTick(object sender, EventArgs e)
        {
            if (menuOpen) DrawMenu();

            // rule check -------------------------------------------------------------
            Vehicle veh;
            bool inCar = InPlayableVehicle(out veh);
            bool engine = inCar && veh.IsEngineRunning;
            bool firstPerson = inCar && Function.Call<int>(Hash.GET_FOLLOW_VEHICLE_CAM_VIEW_MODE) == 4
                               && !Function.Call<bool>(Hash.IS_PAUSE_MENU_ACTIVE);

            if (songs.Count == 0) status = "No songs. Put files in scripts\\MusicPlayer\\Songs";
            else if (!powerOn) status = "Player is OFF";
            else if (!inCar) status = "Waiting: sit in a car";
            else if (!engine) status = "Waiting: start the engine";
            else if (!firstPerson) status = "Paused: switch to first person view";
            else status = "Playing";

            // Rule 3: engine off / left the car => the song stops completely
            if (!powerOn || songs.Count == 0 || !inCar || !engine)
            {
                if (track != null) StopTrack();
                SaveIfDirty();
                return;
            }

            // start the current song when everything is fine
            if (track == null)
            {
                if (!firstPerson) { SaveIfDirty(); return; }  // Rule 1: only starts in first person
                StartCurrent();
            }

            if (track != null)
            {
                if (track.Ended)
                {
                    StopTrack();
                    current = (current + 1) % songs.Count;   // next song automatically
                    dirty = true;
                }
                else
                {
                    float open = Openness(veh);
                    // Rule 1: not in first person => paused (position kept)
                    track.TargetGain = firstPerson ? volume * (1f - 0.35f * open) : 0f;
                    // Rule 2: closed cabin = warm and slightly muffled, open door/roof = brighter and thinner
                    track.Cutoff = 5200f + 6000f * open;
                    track.Wet = 0.20f * (1f - 0.7f * open);
                }
            }
            SaveIfDirty();
        }

        private void StartCurrent()
        {
            if (current < 0 || current >= songs.Count) current = 0;
            try
            {
                track = new CabinTrack(songs[current]);
                track.TargetGain = 0f;
                failCount = 0;
            }
            catch (Exception ex)
            {
                track = null;
                GTA.UI.Notification.Show("~r~Music player: cannot play~s~ " + Path.GetFileName(songs[current]) + " (" + ex.Message + ")");
                failCount++;
                current = (current + 1) % songs.Count;
                if (failCount >= songs.Count)
                {
                    powerOn = false;
                    GTA.UI.Notification.Show("~r~Music player: no playable file found, player turned OFF.");
                    dirty = true;
                }
            }
        }

        private void SaveIfDirty()
        {
            if (dirty && Environment.TickCount - lastSavedTick > 1500) SaveIni();
        }

        // ---------------------------------------------------------------- drawing
        private static void DrawRect(float x, float y, float w, float h, int r, int g, int b, int a)
        {
            Function.Call(Hash.DRAW_RECT, x, y, w, h, r, g, b, a);
        }

        private static void DrawText(string text, float x, float y, float scale, int r, int g, int b, int a, bool center)
        {
            Function.Call(Hash.SET_TEXT_FONT, 4);
            Function.Call(Hash.SET_TEXT_SCALE, 0f, scale);
            Function.Call(Hash.SET_TEXT_COLOUR, r, g, b, a);
            Function.Call(Hash.SET_TEXT_OUTLINE);
            if (center) Function.Call(Hash.SET_TEXT_CENTRE, true);
            Function.Call(Hash.BEGIN_TEXT_COMMAND_DISPLAY_TEXT, "STRING");
            Function.Call(Hash.ADD_TEXT_COMPONENT_SUBSTRING_PLAYER_NAME, text);
            Function.Call(Hash.END_TEXT_COMMAND_DISPLAY_TEXT, x, y, 0);
        }

        private static string ShortName(string path)
        {
            string n = Path.GetFileNameWithoutExtension(path);
            if (n.Length > 34) n = n.Substring(0, 33) + "~";
            return n;
        }

        private void DrawMenu()
        {
            // keep the arrow keys / enter away from the game while the menu is open
            for (int c = 172; c <= 177; c++) Function.Call(Hash.DISABLE_CONTROL_ACTION, 0, c, true);

            const float cx = 0.19f;     // centre of the panel
            const float w = 0.30f;
            const float rowH = 0.034f;
            const int visible = 10;

            int rows = 4 + songs.Count;
            int first = 0;
            if (cursor >= 4)
            {
                int songRow = cursor - 4;
                first = Math.Max(0, Math.Min(songs.Count - visible, songRow - visible / 2));
            }
            int songsShown = Math.Min(visible, songs.Count);
            float totalH = 0.06f + rowH * 4 + 0.03f + rowH * songsShown + 0.05f;
            float top = 0.12f;

            DrawRect(cx, top + totalH / 2f, w, totalH, 8, 8, 12, 200);
            DrawRect(cx, top + 0.022f, w, 0.044f, 20, 120, 220, 230);
            DrawText("MUSIC PLAYER", cx, top + 0.003f, 0.5f, 255, 255, 255, 255, true);

            float y = top + 0.06f;
            string[] head =
            {
                "Player: " + (powerOn ? "ON" : "OFF"),
                "Volume: " + (int)Math.Round(volume * 100f) + "%",
                "<< Previous song",
                "Next song >>"
            };
            for (int i = 0; i < 4; i++)
            {
                DrawRow(cx, y, w, rowH, head[i], cursor == i, false);
                y += rowH;
            }

            y += 0.012f;
            DrawText("Songs (" + songs.Count + ")", cx - w / 2f + 0.01f, y, 0.34f, 150, 200, 255, 255, false);
            y += 0.02f;

            for (int s = first; s < first + songsShown; s++)
            {
                bool playing = (s == current);
                DrawRow(cx, y, w, rowH, (playing ? "> " : "   ") + ShortName(songs[s]), cursor == 4 + s, playing);
                y += rowH;
            }

            float fy = top + totalH - 0.036f;
            DrawText(status, cx, fy, 0.3f, 255, 220, 120, 255, true);
            DrawText("Up/Down  Enter  Left/Right=volume  Back=close", cx, fy + 0.016f, 0.25f, 190, 190, 190, 255, true);
        }

        private static void DrawRow(float cx, float y, float w, float h, string text, bool selected, bool playing)
        {
            if (selected) DrawRect(cx, y + h / 2f - 0.002f, w - 0.01f, h - 0.002f, 255, 255, 255, 60);
            int r = playing ? 120 : 235, g = playing ? 255 : 235, b = playing ? 160 : 235;
            DrawText(text, cx - w / 2f + 0.012f, y, 0.36f, r, g, b, 255, false);
        }
    }
}
