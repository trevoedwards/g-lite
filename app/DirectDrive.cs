using System;
using System.Collections.Generic;
using System.Linq;

// What the RS50 says in one input report (docs/research/rs50.md, section 3): 30 bytes, 31 with the 0 that Windows puts in front. Untried
// on a real one.
static class DirectDriveInput
{
    public const int Handbrake = 4, Used = 22;
    static readonly string[] AxisNames = { "Steering", "Accelerator", "Brake", "Clutch", "Handbrake" };

    // Bit order is the report's; then the D-pad's four directions.
    public static readonly string[] Names =
    {
        "A", "X", "B", "Y", "Right paddle", "Left paddle", "RT", "LT", "View", "Menu", "RSB", "LSB",
        "Gear 1", "Gear 2", "Gear 3", "Gear 4", "Gear 5", "Gear 6", "Gear 7", "Reverse",
        "Right dial right", "Right dial left", "Right dial press", "Left dial right", "Left dial left", "Left dial press", "Logo", "GL", "GR",
        "D-pad up", "D-pad right", "D-pad down", "D-pad left"
    };

    public static readonly int[] Order =
        { 29, 31, 32, 30, 5, 4, 0, 1, 2, 3, 7, 6, 11, 10, 8, 9, 27, 28, 24, 23, 25, 21, 20, 22, 12, 13, 14, 15, 16, 17, 18, 19, 26 };

    public static readonly WheelLayout Layout = new WheelLayout
    {
        Names = Names, AxisNames = AxisNames, Order = Order, Decode = Decode, Used = Used,
        Pedals = new[] { WheelState.Clutch, WheelState.Brake, WheelState.Accelerator, Handbrake },
        Labels = new[]
        {
            "A", "X", "B", "Y", "Pad R", "Pad L", "RT", "LT", "View", "Menu", "RSB", "LSB", "1", "2", "3", "4", "5", "6", "7", "R",
            "R +", "R −", "R dial", "L +", "L −", "L dial", "Logo", "GL", "GR", "Up", "Right", "Down", "Left"
        }
    };

    // Centred, the pedals up: they send 0 then, and FFFF pressed.
    public static WheelState AtRest()
    {
        var state = new WheelState { Values = new int[AxisNames.Length] };
        state.Values[WheelState.Steering] = 0x8000;
        return state;
    }

    static WheelState Decode(byte[] report, int length)
    {
        if (length < Used || report[0] != 0) return null;
        var state = AtRest();
        state.Down = (uint)(report[1] >> 4) | (long)report[2] << 4 | (long)(report[3] & 0x7F) << 12 | (long)report[4] << 19
            | (long)(report[21] & 3) << 27 | (long)(uint)WheelState.Directions(report[1] & 0x0F) << 29;
        for (int axis = 0; axis < state.Values.Length; axis++) state.Values[axis] = report[5 + 2 * axis] | report[6 + 2 * axis] << 8;
        state.Raw = report.Take(length).ToArray();
        return state;
    }
}

// One of the RS50's settings: its HID++ feature, the functions that read and set it, and how many bytes it is.
class DirectDriveSetting
{
    public string Name;
    public int Feature, Read, Write, Length;

    // Places in All, in DirectDriveState.Values and in what a screen asks for. The first ones, up to Onboard, are kept in each of the
    // wheel's profiles; the first ones up to InPreset are in a G-Lite preset.
    public const int Range = 0, Strength = 1, Damping = 2, Filter = 3, AutomaticFilter = 4, TrueForce = 5, BrakeForce = 6, InPreset = 7,
        LightEffect = 7, Brightness = 8, Onboard = 9, CombinedPedals = 9,
        // A curve on each axis (0x80A4), not a value: the steering's, then the accelerator's, the brake's and the clutch's.
        Sensitivity = 10, SensitivityAxes = 4, Count = Sensitivity + SensitivityAxes;

    // Damping is read with fn 0: its fn 1 sets it, to 0 when it's sent empty. TrueForce's fn 1 is an event.
    public static readonly DirectDriveSetting[] All =
    {
        new DirectDriveSetting { Name = "Rotation range", Feature = 0x8138, Read = 1, Write = 2, Length = 2 },
        new DirectDriveSetting { Name = "Strength", Feature = 0x8136, Read = 1, Write = 2, Length = 2 },
        new DirectDriveSetting { Name = "Damping", Feature = 0x8133, Read = 0, Write = 1, Length = 2 },
        new DirectDriveSetting { Name = "Force feedback filter", Feature = 0x8140, Read = 1, Write = 2, Length = 3 },
        new DirectDriveSetting { Name = "Automatic filter", Feature = 0x8140, Read = 1, Write = 2, Length = 3 },
        new DirectDriveSetting { Name = "TrueForce", Feature = 0x8139, Read = 2, Write = 3, Length = 2 },
        new DirectDriveSetting { Name = "Brake force", Feature = 0x8134, Read = 1, Write = 2, Length = 2 },
        new DirectDriveSetting { Name = "Effect", Feature = 0x807A, Read = 2, Write = 3, Length = 1 },
        new DirectDriveSetting { Name = "Brightness", Feature = 0x8040, Read = 1, Write = 2, Length = 2 },
        new DirectDriveSetting { Name = "Combined pedals", Feature = 0x80D0, Read = 0, Write = 1, Length = 1 },
        new DirectDriveSetting { Name = "Steering sensitivity" }, new DirectDriveSetting { Name = "Accelerator sensitivity" },
        new DirectDriveSetting { Name = "Brake sensitivity" }, new DirectDriveSetting { Name = "Clutch sensitivity" }
    };

    // Degrees, tenths of a Nm, the filter's level. The motor's full 8 Nm is FFFF, the most the setting can say; under 1 Nm isn't a strength the wheel offers.
    public const int LeastRange = 90, MostRange = 2700, LeastStrength = 10, MostStrength = 80, MostFilter = 15;
    const byte AutomaticBit = 4;

    // In the unit the screen shows: degrees, tenths of a Nm, percent, the filter's level, 1 or 0 for on and off, the effect's number.
    public static int Decode(int setting, byte[] kept)
    {
        int value = kept[0] << 8 | (kept.Length > 1 ? kept[1] : 0);
        switch (setting)
        {
            case Range: case Brightness: return value;
            case Strength: return (int)Math.Round((value + 1) * 10 / 8192.0);
            case Filter: return kept[1] << 8 | kept[2];
            case AutomaticFilter: return (kept[0] & AutomaticBit) != 0 ? 1 : 0;
            case LightEffect: case CombinedPedals: return kept[0];
            default: return (int)Math.Round(value * 100 / 65535.0);
        }
    }

    // Always within what the wheel takes. kept is what it has now, for the filter's other flags.
    public static byte[] Encode(int setting, int value, byte[] kept)
    {
        Func<int, int, int> within = (least, most) => Math.Max(least, Math.Min(most, value));
        Func<int, byte[]> two = number => new[] { (byte)(number >> 8), (byte)number };
        switch (setting)
        {
            case Range: return two(within(LeastRange, MostRange) / 10 * 10);
            case Strength: return two((int)Math.Round(within(LeastStrength, MostStrength) * 819.2) - 1);
            case Filter: return new[] { kept[0], (byte)0, (byte)within(1, MostFilter) };
            case AutomaticFilter: return new[] { (byte)(value != 0 ? kept[0] | AutomaticBit : kept[0] & ~AutomaticBit), kept[1], kept[2] };
            case Brightness: return two(within(0, 100));
            case LightEffect: return new[] { (byte)within(1, 9) };
            case CombinedPedals: return new[] { (byte)within(0, 1) };
            default: return two((int)Math.Round(within(0, 100) * 655.35));
        }
    }
}

// The RS50's settings as last read.
class DirectDriveState
{
    // Unknown: the wheel didn't say; also, in what a screen asks for, not asked. Custom: a curve that isn't one of G-Lite's sensitivities.
    public const int Unknown = -1, Custom = -2;
    // 0 is desktop, the others the wheel's own.
    public int Profile, Profiles;
    public int LeastRange = DirectDriveSetting.LeastRange, MostRange = DirectDriveSetting.MostRange;
    public readonly int[] Values = Enumerable.Repeat(Unknown, DirectDriveSetting.Count).ToArray();
    // As the wheel sent them.
    public readonly byte[][] Kept = new byte[DirectDriveSetting.Sensitivity][];

    const string ProfileKey = "8137";

    // For Backups: what the profile keeps, by feature.
    public Dictionary<string, byte[]> Backup()
    {
        var data = new Dictionary<string, byte[]> { { ProfileKey, new[] { (byte)Profile } } };
        for (int setting = 0; setting < DirectDriveSetting.Onboard; setting++)
            if (Kept[setting] != null) data[DirectDriveSetting.All[setting].Feature.ToString("X4")] = Kept[setting];
        return data;
    }

    public static int BackupProfile(Backups.Entry entry)
    {
        var profile = entry.Get(ProfileKey);
        return profile == null || profile.Length == 0 ? Unknown : profile[0];
    }

    // What to ask for to have a backup's settings again.
    public static int[] FromBackup(Backups.Entry entry)
    {
        var values = Enumerable.Repeat(Unknown, DirectDriveSetting.Count).ToArray();
        for (int setting = 0; setting < DirectDriveSetting.Onboard; setting++)
        {
            var kept = entry.Get(DirectDriveSetting.All[setting].Feature.ToString("X4"));
            if (kept != null && kept.Length == DirectDriveSetting.All[setting].Length) values[setting] = DirectDriveSetting.Decode(setting, kept);
        }
        return values;
    }
}

// The RS50's HID++ calls (docs/research/rs50.md, sections 2 and 5). Untried on a real one.
static class DirectDriveProtocol
{
    const int Profiles = 0x8137, Curves = 0x80A4, Center = 0x812C, Lights = 0x807A;
    public const byte Motor = 5;
    public const int LightCount = 10;
    const int MostProfiles = 5;

    // One read of the whole wheel: a feature that never answers is left out, but a second one means that the wheel is gone.
    class Reader
    {
        public Hidpp Device;
        public int Misses;

        // Null when the wheel lacks the feature, refuses or doesn't answer.
        public byte[] Read(int feature, int fn, params byte[] parameters)
        {
            try { return Device.Call(Device.FeatureIndex(feature), fn, parameters); }
            catch (NotSupportedException) { return null; }
            catch (HidppError) { return null; }
            catch (TimeoutException) { if (++Misses > 1) throw; return null; }
        }
    }

    // before: what it doesn't know isn't asked again, and the curves are taken from it, since they take several calls each.
    public static DirectDriveState Read(Hidpp hidpp, DirectDriveState before = null)
    {
        var state = new DirectDriveState();
        // The profile has to answer.
        var reader = new Reader { Device = hidpp, Misses = 1 };
        var profile = reader.Read(Profiles, 1);
        reader.Misses = 0;
        // Without it, G-Lite can't say where a change would be kept.
        if (profile == null) throw new RefusedException("The wheel doesn't say which profile it's on. Is it in PC mode?");
        state.Profile = profile[0];
        var count = reader.Read(Profiles, 0);
        state.Profiles = Math.Min(MostProfiles, Math.Max(state.Profile, count == null ? 0 : (int)count[0]));
        // The order of the limits isn't settled: the smallest and the largest of those that can be one.
        var limits = reader.Read(DirectDriveSetting.All[DirectDriveSetting.Range].Feature, 0);
        var ends = (limits == null ? new int[0] : new[] { limits[0] << 8 | limits[1], limits[2] << 8 | limits[3], limits[4] << 8 | limits[5] })
            .Where(end => end >= DirectDriveSetting.LeastRange && end <= DirectDriveSetting.MostRange).ToList();
        if (ends.Distinct().Count() > 1) { state.LeastRange = ends.Min(); state.MostRange = ends.Max(); }
        for (int setting = 0; setting < DirectDriveSetting.Sensitivity; setting++)
        {
            var item = DirectDriveSetting.All[setting];
            if (before != null && before.Kept[setting] == null) continue;
            // The filter's level and its switch are one answer.
            var answer = setting == DirectDriveSetting.AutomaticFilter ? state.Kept[DirectDriveSetting.Filter] : reader.Read(item.Feature, item.Read);
            if (answer == null || answer.Length < item.Length) continue;
            state.Kept[setting] = answer.Take(item.Length).ToArray();
            state.Values[setting] = DirectDriveSetting.Decode(setting, state.Kept[setting]);
        }
        for (int axis = 0; axis < DirectDriveSetting.SensitivityAxes; axis++)
        {
            int sensitivity = before != null ? before.Values[DirectDriveSetting.Sensitivity + axis] : ReadSensitivity(reader, axis);
            state.Values[DirectDriveSetting.Sensitivity + axis] = sensitivity == Unreadable ? DirectDriveState.Custom : sensitivity;
        }
        return state;
    }

    // One value, in the unit the screen shows. now is what was just read; it's kept up to date, for the next one.
    public static void Write(Hidpp hidpp, DirectDriveState now, int setting, int value)
    {
        if (setting >= DirectDriveSetting.Sensitivity)
        {
            int axis = setting - DirectDriveSetting.Sensitivity;
            WriteSensitivity(hidpp, axis, value);
            // A wheel that doesn't give its points back took the curve all the same.
            int read = ReadSensitivity(new Reader { Device = hidpp, Misses = 1 }, axis);
            now.Values[setting] = read == Unreadable ? value : read;
            return;
        }
        var item = DirectDriveSetting.All[setting];
        // Not the filter's flags by guess, nor what the wheel didn't answer for.
        if (now.Kept[setting] == null) throw new RefusedException("The wheel doesn't give its " + item.Name.ToLowerInvariant() + ", so it isn't changed.");
        var bytes = DirectDriveSetting.Encode(setting, value, now.Kept[setting]);
        hidpp.Call(hidpp.FeatureIndex(item.Feature), item.Write, bytes);
        for (int other = 0; other < now.Kept.Length; other++)
            if (DirectDriveSetting.All[other].Feature == item.Feature) now.Kept[other] = bytes;
    }

    public static void SetProfile(Hidpp hidpp, int profile) { hidpp.Call(hidpp.FeatureIndex(Profiles), 2, (byte)profile); }

    // How many of the ten rev lights are lit, for the test.
    public static void SetLights(Hidpp hidpp, int level) { hidpp.Call(hidpp.FeatureIndex(Lights), 6, 0, 1, 0, LightCount, 0, (byte)level); }

    // A sensitivity is where an axis gives half of what it can: halfway at 50, sooner above it, as the G29's pedals (AxisRange.Pedal).
    // On the steering, half of each side. G HUB draws another curve for its own.
    public static int[] SensitivityPoints(int axis, int sensitivity)
    {
        double travel = 0.9 - 0.008 * Math.Max(0, Math.Min(100, sensitivity));
        if (axis != WheelState.Steering) return new[] { 0, 0, (int)Math.Round(travel * 0xFFFF), 0x8000, 0xFFFF, 0xFFFF };
        int side = (int)Math.Round(travel * 0x7FFF);
        return new[] { 0, 0, 0x8000 - side, 0x4000, 0x8000, 0x8000, 0x8000 + side, 0xC000, 0xFFFF, 0xFFFF };
    }

    static void WriteSensitivity(Hidpp hidpp, int axis, int sensitivity)
    {
        byte feature = hidpp.FeatureIndex(Curves);
        if (sensitivity == AxisRange.Linear) { hidpp.Call(feature, 6, (byte)axis); return; }
        var points = SensitivityPoints(axis, sensitivity);
        hidpp.Call(feature, 3, (byte)axis);
        // Up to three points a call.
        for (int first = 0; first < points.Length; first += 6)
        {
            var part = points.Skip(first).Take(6).ToList();
            hidpp.Call(feature, 4, new[] { (byte)(part.Count / 2) }.Concat(part.SelectMany(value => new[] { (byte)(value >> 8), (byte)value })).ToArray());
        }
        hidpp.Call(feature, 5);
    }

    // The steering's curve as it is now, since G HUB may have set one meanwhile; a wheel without curves is a straight line. now is what
    // was known of it, for a wheel that doesn't give its points back.
    public static int SteeringSensitivity(Hidpp hidpp, DirectDriveState now)
    {
        try { hidpp.FeatureIndex(Curves); }
        catch (NotSupportedException) { return AxisRange.Linear; }
        int read = ReadSensitivity(new Reader { Device = hidpp, Misses = 1 }, WheelState.Steering);
        return read == Unreadable ? now.Values[DirectDriveSetting.Sensitivity] : read;
    }

    // Points are loaded, but the wheel doesn't give them.
    const int Unreadable = -3;

    static int ReadSensitivity(Reader reader, int axis)
    {
        var info = reader.Read(Curves, 1, (byte)axis);
        if (info == null) return DirectDriveState.Unknown;
        int count = info[6] << 8 | info[7];
        // None loaded: the built-in curve, a straight line.
        if (count == 0) return AxisRange.Linear;
        bool unreadable = false;
        Func<int, int[]> point = index =>
        {
            var answer = unreadable ? null : reader.Read(Curves, 7, (byte)axis, (byte)(index >> 8), (byte)index);
            unreadable = answer == null;
            return answer == null ? new[] { -1, -1 } : new[] { answer[1] << 8 | answer[2], answer[3] << 8 | answer[4] };
        };
        if (count == SensitivityPoints(axis, AxisRange.Linear).Length / 2)
        {
            int middle = axis == WheelState.Steering ? 3 : 1;
            var bend = point(middle);
            for (int sensitivity = 0; sensitivity <= 100; sensitivity += AxisRange.SensitivityStep)
            {
                var points = SensitivityPoints(axis, sensitivity);
                if (Math.Abs(points[2 * middle] - bend[0]) <= 1 && Math.Abs(points[2 * middle + 1] - bend[1]) <= 1) return sensitivity;
            }
        }
        bool straight = new[] { 0, count / 4, count / 2, 3 * count / 4, count - 1 }.Distinct().Select(point)
            .All(read => read[0] >= 0 && Math.Abs(read[0] - read[1]) <= 0xFFFF / 100);
        return unreadable ? Unreadable : straight ? AxisRange.Linear : DirectDriveState.Custom;
    }

    // Where the wheel is held now becomes straight ahead, kept by the motor. Read twice: held still, it's the same (forza-drift-dash).
    // Returns the center it had, for the log.
    public static int SetCenter(Hidpp motor, Action pause)
    {
        byte feature;
        try { feature = motor.FeatureIndex(Center); }
        catch (NotSupportedException) { throw new RefusedException("The wheel's motor doesn't offer its center"); }
        Func<int, int> read = fn => { var answer = motor.Call(feature, fn); return answer[0] << 8 | answer[1]; };
        int before = read(2), first = read(1);
        pause();
        int position = read(1), moved = Math.Abs((short)(position - first));
        if (moved > 200) throw new RefusedException("The wheel moved, so its center wasn't changed. Hold it still and try again.");
        motor.Call(feature, 3, (byte)(position >> 8), (byte)position);
        return before;
    }
}
