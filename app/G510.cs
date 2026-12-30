using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

class G510Settings
{
    public const int Static = 0, Breathe = 1, Cycle = 2, MinPeriod = 1000, MaxPeriod = 20000;
    public static readonly string[] Effects = { "Off", "Static", "Breathe", "Cycle" };

    public bool On = true;
    public int Color = 0xFFFFFF, Bright = 100, Effect = Static, Period = 5000;
    // The G710+'s two zones in place of the colour and effects, each 0 (off) to G710Lighting.Brightest; -1 on the others.
    public int GamingLevel = -1, OtherLevel = -1;

    public G510Settings Clone() { return (G510Settings)MemberwiseClone(); }

    public bool Same(G510Settings other)
    {
        return other != null && On == other.On && Color == other.Color && Bright == other.Bright && Effect == other.Effect
            && (Effect == Static || Period == other.Period) && GamingLevel == other.GamingLevel && OtherLevel == other.OtherLevel;
    }

    public string ToText()
    {
        if (GamingLevel >= 0) return "levels," + GamingLevel + "," + OtherLevel;
        return (On ? 1 : 0) + "," + Color.ToString("X6") + "," + Bright + (Effect == Static ? "" : "," + Effect + "," + Period);
    }

    public static G510Settings FromText(string text)
    {
        var parts = (text ?? "").Split(',');
        int color, bright, effect = Static, period = 5000, gaming, other;
        if (parts[0] == "levels")
            return parts.Length == 3 && int.TryParse(parts[1], out gaming) && int.TryParse(parts[2], out other)
                && gaming >= 0 && gaming <= G710Lighting.Brightest && other >= 0 && other <= G710Lighting.Brightest
                ? new G510Settings { GamingLevel = gaming, OtherLevel = other } : null;
        if (parts.Length < 3 || !int.TryParse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out color)
            || !int.TryParse(parts[2], out bright))
            return null;
        if (parts.Length >= 5
            && (!int.TryParse(parts[3], out effect) || effect < Static || effect > Cycle || !int.TryParse(parts[4], out period)))
        {
            effect = Static;
            period = 5000;
        }
        return new G510Settings
        {
            On = parts[0] != "0", Color = color & 0xFFFFFF, Bright = Math.Max(1, Math.Min(100, bright)),
            Effect = effect, Period = Math.Max(MinPeriod, Math.Min(MaxPeriod, period))
        };
    }
}

// What differs between the keyboards G510Page drives. The G19 works like the G510 on its vendor collection, with other report ids:
// colour 07 and M key lights 05 (docs/G19.md, from G19Control's measurements, facts only). The G710+ has a white light in two zones of
// five levels each (G710Lighting, docs/research/g710.md).
class G510Model
{
    public string Layout;
    public byte Backlight, BankLights, KeysReport;
    // M1 to M3's bits in the BankLights report.
    public byte[] BankBits = { 0x80, 0x40, 0x20 };
    public int GKeys;
    // Where the Game mode switch is read: the G510's in an input report (03), the G710+'s in a feature report (05). The G19's isn't known.
    public bool ReadsGameSwitch;
    // The light is two levels, not a colour.
    public bool HasLevels;
    // What an unbound G key types by itself, for the Bindings view; null when it types nothing.
    public string TypedByDefault;
    // The G710+ keeps what each G key types (G710Keys), so G-Lite turns off the keys it acts on there.
    public bool HasTypedKeys;
    // The G19 types F1 to F12 along with its G keys (FunctionKeyGuard). Its unbound keys are left to do that, so their row says Default;
    // Disabled (G510Keys.Disabled) swallows the F key and sends nothing.
    public bool TypesFunctionKeys;
    public ButtonAction[] Actions;

    public static readonly G510Model G510 = new G510Model
    {
        Layout = "g510.json", Backlight = 0x05, BankLights = 0x04, KeysReport = G510Keys.KeysReport, GKeys = 18, ReadsGameSwitch = true,
        Actions = Bindings.KeyboardActions
    };
    public static readonly G510Model G19 = new G510Model
    {
        Layout = "g19.json", Backlight = 0x07, BankLights = 0x05, KeysReport = 0x02, GKeys = 12, TypesFunctionKeys = true,
        TypedByDefault = "the F key", Actions = WithDefault()
    };
    public static readonly G510Model G710 = new G510Model
    {
        Layout = "g710.json", BankLights = 0x06, BankBits = new byte[] { 0x10, 0x20, 0x40 }, KeysReport = 0x03, GKeys = 6,
        ReadsGameSwitch = true, HasLevels = true, HasTypedKeys = true, TypedByDefault = "1 to 6", Actions = WithDefault()
    };

    // For G keys that type something by themselves: Default (left to it) and Disabled in Disabled's place.
    static ButtonAction[] WithDefault()
    {
        return Bindings.KeyboardActions
            .SelectMany(action => action.Bytes.SequenceEqual(G510Keys.Unbound)
                ? new[] { new ButtonAction("Default", "80000000"), new ButtonAction("Disabled", "90000000") }
                : new[] { action }).ToArray();
    }

    public static G510Model For(FoundDevice found) { return found.IsG19 ? G19 : found.IsG710 ? G710 : G510; }

    // Whether G-Lite takes a G key bound to this: to send it, or for Disabled to stop what the key types by itself.
    public bool Handles(byte[] binding)
    {
        return BindingInput.Acts(binding) || (TypedByDefault != null && binding != null && binding.SequenceEqual(G510Keys.Disabled));
    }

    public string[] Names { get { return Enumerable.Range(1, GKeys).Select(number => "G" + number).ToArray(); } }

    // The G keys down and the M keys (M1 to M3) down in an input report, as bits; false for another report. The G510's report 03
    // (hid-lg-g15): G1–G16 in bytes 1 and 2, G17 and G18 byte 3 bits 0 and 1, M1–M3 byte 3 bits 4 to 6. The G19's report 02 (G19Control):
    // bytes 1 and 2 little endian, G1–G12 bits 0 to 11, M1–M3 bits 12 to 14. The G710+'s report 03 (g710-keys): G1–G6 byte 1 bits 0
    // to 5, M1–M3 byte 2 bits 4 to 6.
    public bool Decode(byte[] report, int length, out int keys, out int banks)
    {
        keys = banks = 0;
        if (length < 4 || report[0] != KeysReport) return false;
        if (KeysReport == 0x02)
        {
            int value = report[1] | report[2] << 8;
            keys = value & 0xFFF;
            banks = value >> 12 & 7;
        }
        else if (HasTypedKeys)
        {
            keys = report[1] & 0x3F;
            banks = report[2] >> 4 & 7;
        }
        else
        {
            keys = report[1] | report[2] << 8 | (report[3] & 3) << 16;
            banks = report[3] >> 4 & 7;
        }
        return true;
    }
}

// The G510 and G510s backlight: one colour for the whole keyboard in feature report 0x05 (`05 R G B`; the G19's 0x07),
// with no brightness or effects of its own, so brightness scales the colour and G-Lite runs Breathe and Cycle
// by sending frames. From the Linux driver hid-lg-g15 (facts only) and its report (docs/G510.md).
static class G510Lighting
{
    public static int Read(Hidpp hidpp, G510Model model)
    {
        var report = hidpp.GetFeature(model.Backlight);
        return report[1] << 16 | report[2] << 8 | report[3];
    }

    // The light the keyboard shows now, as settings.
    // exact: false when it's between the G710+'s levels.
    public static G510Settings Shown(Hidpp hidpp, G510Model model, out bool exact)
    {
        exact = true;
        if (model.HasLevels) return G710Lighting.Read(hidpp, out exact);
        int color = Read(hidpp, model);
        return new G510Settings { On = color != 0, Color = color == 0 ? 0xFFFFFF : color };
    }

    // Breathe and Cycle are sent frame by frame instead (Set).
    public static void Send(Hidpp hidpp, G510Model model, G510Settings want)
    {
        if (model.HasLevels) G710Lighting.Set(hidpp, want); else Set(hidpp, model, Frame(want, 0));
    }

    static int Scale(int color, double factor)
    {
        return (int)((color >> 16 & 0xFF) * factor) << 16 | (int)((color >> 8 & 0xFF) * factor) << 8 | (int)((color & 0xFF) * factor);
    }

    public static int Frame(G510Settings settings, double milliseconds)
    {
        if (!settings.On) return 0;
        double brightness = settings.Bright / 100.0, phase = milliseconds % settings.Period / settings.Period;
        if (settings.Effect == G510Settings.Breathe) return Scale(settings.Color, brightness * (0.5 - 0.5 * Math.Cos(2 * Math.PI * phase)));
        if (settings.Effect == G510Settings.Cycle) return Scale(LitraProtocol.Hue(phase), brightness);
        return Scale(settings.Color, brightness);
    }

    public static void Set(Hidpp hidpp, G510Model model, int color, bool quiet = false)
    {
        var report = new[] { model.Backlight, (byte)(color >> 16), (byte)(color >> 8), (byte)color };
        if (quiet) hidpp.SetFeatureUnlogged(report); else hidpp.SetFeature(report);
    }
}

// The G710+'s light: WASD and the arrow keys, and the other keys, each at one of five levels, which the keyboard counts from 0, the
// brightest, to 4, off. From g710-keys' captures and the other projects in docs/research/g710.md.
static class G710Lighting
{
    public const int Brightest = 4;
    // Feature report 07's value for each level, off first.
    static readonly int[] Values = { 0, 0x01DF, 0x07DF, 0x118F, 0x2000 };

    static int Level(int value)
    {
        return Enumerable.Range(0, Values.Length).OrderBy(level => Math.Abs(Values[level] - value)).First();
    }

    // 07 is the light as it is, 08 reads back the levels it starts with. LGS writes 07, which can hold values between the levels: the
    // nearest one is shown. G-Lite never writes 07: the keyboard's light buttons no longer match the light after it.
    public static G510Settings Read(Hidpp hidpp, out bool exact)
    {
        var report = hidpp.GetFeature(0x07);
        int gaming = report[1] | report[2] << 8, other = report[3] | report[4] << 8;
        exact = Values.Contains(gaming) && Values.Contains(other);
        return new G510Settings { GamingLevel = Level(gaming), OtherLevel = Level(other) };
    }

    public static void Set(Hidpp hidpp, G510Settings want)
    {
        hidpp.SetFeature(0x08, (byte)(Brightest - want.GamingLevel), (byte)(Brightest - want.OtherLevel), 0x00);
    }

    // Input report 04, sent when one of the keyboard's two light buttons is pressed and when Game mode changes. It holds the levels, but
    // 07 has them by then, and is still right when G-Lite set the light since.
    public static bool Changed(byte[] report, int length) { return length > 0 && report[0] == 0x04; }
}

// What the G710+'s G keys type: a key usage each in feature report 09 (bytes 1 to 6, the other six 0), 1 to 6 from the moment it's
// plugged in, 0 for nothing. Input report 03 says which are down either way.
static class G710Keys
{
    // null for the keyboard's own.
    public static byte[] Table(byte[][] bindings)
    {
        var report = new byte[13];
        report[0] = 0x09;
        for (int key = 0; key < G510Model.G710.GKeys; key++)
            report[key + 1] = bindings != null && G510Model.G710.Handles(bindings[key]) ? (byte)0 : (byte)(0x1E + key);
        return report;
    }
}

// The G510's G keys and Game mode switch. Input report 0x03 (hid-lg-g15, facts only): G1–G8 in byte 1, G9–G16 in byte 2, G17 and
// G18 bits 0 and 1 of byte 3, the Game mode switch bit 2 (the keyboard turns its Windows keys off itself), M1–M3 and MR bits 4 to 7.
// The keyboard keeps no bindings: G-Lite keeps three sets, one per M key, as `gkeys.<device>.m1` to `.m3`, a binding (Buttons.cs's
// four bytes) per key in hex, and sends them itself while it runs (GKeyListener, BindingInput).
static class G510Keys
{
    public const int Banks = 3;
    public const byte KeysReport = 0x03;
    public static readonly byte[] Unbound = { 0x80, 0x00, 0x00, 0x00 };
    // The G19's Disabled, apart from its Default (Unbound): G HUB's "no action" special, which Bindings.Describe already calls Disabled.
    public static readonly byte[] Disabled = { 0x90, 0x00, 0x00, 0x00 };

    public static byte[][] FromText(string text, int count)
    {
        var parts = (text ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        return Enumerable.Range(0, count).Select(i =>
        {
            uint value;
            return i < parts.Length && parts[i].Length == 8
                && uint.TryParse(parts[i], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value)
                ? new[] { (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value }
                : (byte[])Unbound.Clone();
        }).ToArray();
    }

    public static string ToText(byte[][] bindings)
    {
        return string.Join(" ", bindings.Select(binding => string.Concat(binding.Select(part => part.ToString("X2")))));
    }

    // Feature 0x04 lights the M keys, one bit each: M1 0x80, M2 0x40, M3 0x20, MR 0x10 (hid-lg-g15; its report reads 80). The G19's
    // is 0x05, with the same bits. The G710+'s is 0x06: M1 0x10, M2 0x20, M3 0x40, MR 0x80.
    public static void LightBank(Hidpp hidpp, G510Model model, int bank) { hidpp.SetFeature(model.BankLights, model.BankBits[bank]); }

    // The M key lit, or fallback when none of M1 to M3 is.
    public static int LitBank(Hidpp hidpp, G510Model model, int fallback)
    {
        int mask = hidpp.GetFeature(model.BankLights)[1];
        for (int bank = 0; bank < Banks; bank++) if ((mask & model.BankBits[bank]) != 0) return bank;
        return fallback;
    }

    // Asked for once (GET_REPORT), not listened to.
    public static bool GameMode(Hidpp hidpp, G510Model model)
    {
        if (model.HasLevels) return hidpp.GetFeature(0x05)[1] != 0;
        var report = hidpp.GetInput(KeysReport);
        if (report.Length < 4) throw new System.IO.IOException("Input report " + KeysReport.ToString("X2") + " is too short");
        return (report[3] & 0x04) != 0;
    }
}

// Reads the G keys' input report while G-Lite runs (G510Model.Decode) and says what changed: a G key down or up, an M key pressed, the
// light set on the G710+ itself.
// Overlapped reads, so no thread waits between key presses; the callbacks run on a thread pool thread. It ends when the keyboard goes
// away.
class GKeyListener : IDisposable
{
    readonly FileStream stream;
    volatile bool done;

    public GKeyListener(string path, G510Model model, Action<int, bool> gKey, Action<int> mKey, Action light, Action<string> ended)
    {
        var handle = Devices.Open(path);
        if (handle.IsInvalid) throw new IOException("Can't listen to the G keys (error " + Marshal.GetLastWin32Error() + ")");
        // One report a read: a larger buffer gets every report queued since the last, and only the first would be decoded, so a quick
        // tap's release could be lost with its key left held.
        reportLength = Hidpp.InputLength(handle);
        stream = new FileStream(handle, FileAccess.ReadWrite, 1, true);
        Listen(model, gKey, mKey, light, ended);
    }

    readonly int reportLength;

    async void Listen(G510Model model, Action<int, bool> gKey, Action<int> mKey, Action light, Action<string> ended)
    {
        var buffer = new byte[Math.Max(4, reportLength)];
        int keysDown = 0, banksDown = 0;
        string why = "the keyboard stopped answering";
        while (!done)
        {
            int read, keys, banks;
            try { read = await stream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false); }
            catch (Exception ex) { why = ex.Message; break; }
            if (read <= 0) break;
            if (!model.Decode(buffer, read, out keys, out banks))
            {
                try { if (model.HasLevels && G710Lighting.Changed(buffer, read)) light(); }
                catch (Exception ex) { Log.Add("G keys", "error", ex.Message); }
                continue;
            }
            try
            {
                for (int key = 0; key < model.GKeys; key++)
                    if (((keys ^ keysDown) >> key & 1) != 0) gKey(key, (keys >> key & 1) != 0);
                for (int bank = 0; bank < G510Keys.Banks; bank++)
                    if (((banks & ~banksDown) >> bank & 1) != 0) mKey(bank);
            }
            catch (Exception ex) { Log.Add("G keys", "error", ex.Message); }
            keysDown = keys;
            banksDown = banks;
        }
        // An exception leaving an async void would end G-Lite.
        try { if (!done) ended(why); }
        catch (Exception ex) { Log.Add("G keys", "error", ex.Message); }
    }

    public void Dispose() { done = true; stream.Dispose(); }
}

// Without Logitech software, the G19 types F1 to F12 on its keyboard collection along with G1 to G12. G19Control measured the G key's
// report 9 to 16 ms before its F key, and its release 8 to 9 ms before the F key's. A low-level hook can't tell which keyboard a key came
// from, so for a G key G-Lite acts on, its F key is swallowed: down and repeats while the G key is held, and down or up within 150 ms
// of its release. Keys sent with SendInput (injected, G-Lite's own bindings too) pass. Installed on the UI thread, whose message loop
// runs the hook; if that thread is too busy, Windows skips the hook and the F key gets through.
class FunctionKeyGuard : IDisposable
{
    delegate IntPtr HookProcedure(int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll")] static extern IntPtr SetWindowsHookEx(int hookType, HookProcedure callback, IntPtr module, uint threadId);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hookHandle);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hookHandle, int code, IntPtr message, IntPtr data);
    [DllImport("kernel32.dll")] static extern IntPtr GetModuleHandle(string name);

    const int KeyboardLowLevel = 13, KeyUp = 0x101, SystemKeyUp = 0x105, InjectedFlag = 0x10, FirstFunctionKey = 0x70, Count = 12;
    static readonly TimeSpan ReleaseWindow = TimeSpan.FromMilliseconds(150);
    readonly HookProcedure procedure;
    readonly bool[] held = new bool[Count];
    readonly DateTime[] releasedUntil = new DateTime[Count];
    IntPtr hook;

    public FunctionKeyGuard()
    {
        procedure = Hooked;
        hook = SetWindowsHookEx(KeyboardLowLevel, procedure, GetModuleHandle(null), 0);
    }

    public void Hold(int key) { lock (held) held[key] = true; }

    public void Let(int key)
    {
        lock (held)
        {
            held[key] = false;
            releasedUntil[key] = DateTime.UtcNow + ReleaseWindow;
        }
    }

    IntPtr Hooked(int code, IntPtr message, IntPtr data)
    {
        if (code >= 0 && (Marshal.ReadInt32(data, 8) & InjectedFlag) == 0)
        {
            int key = Marshal.ReadInt32(data, 0) - FirstFunctionKey;
            if (key >= 0 && key < Count)
                lock (held)
                    if (held[key] || DateTime.UtcNow < releasedUntil[key])
                    {
                        if (message == (IntPtr)KeyUp || message == (IntPtr)SystemKeyUp) releasedUntil[key] = DateTime.MinValue;
                        return (IntPtr)1;
                    }
        }
        return CallNextHookEx(hook, code, message, data);
    }

    public void Dispose()
    {
        if (hook != IntPtr.Zero) UnhookWindowsHookEx(hook);
        hook = IntPtr.Zero;
    }
}
