using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

// What the A30 holds, as it last said or was last sent (docs/research/a30.md); -1, or null, for what it never said. Volume and the game/voice mix are the
// headset's own controls, so presets keep only the rest.
class A30Settings : ICenturionSettings<A30Settings>
{
    public int Volume = -1, Mix = -1, Mode = -1;
    // Turn off after, in minutes, 0 never.
    public int Sleep = -1;
    // The headset answered that its timer or its equalizer isn't at the known index (A30Protocol.ListDiffers), so other features may have moved too.
    public bool OtherFeatureList;
    // A volume that can be set, its level not known: only the event of turning off gave it (A30Protocol.TurnedOff).
    public const int LevelNotSaid = -2;
    // By microphone (A30Protocol.Internal, Boom).
    public int[] Sidetone = { -1, -1 }, NoiseGate = { -1, -1 };
    // The Custom equalizer's gains in dB, kept while another preset plays.
    public int[] Gains;

    // Some headsets never say their equalizer or their volume (#60). Events for these three at their known indexes show the feature list
    // is the one astro-a30-port read, whose app writes both at their indexes through the same dongle without hearing them first.
    bool KnownFeatureList { get { return !OtherFeatureList && Mix >= 0 && Sidetone.All(level => level >= 0) && NoiseGate.All(gate => gate >= 0); } }
    public bool TakesVolume { get { return Volume != -1 || KnownFeatureList; } }
    public bool TakesEqualizer { get { return Mode >= 0 || KnownFeatureList; } }

    public A30Settings Clone()
    {
        var copy = (A30Settings)MemberwiseClone();
        copy.Sidetone = (int[])Sidetone.Clone();
        copy.NoiseGate = (int[])NoiseGate.Clone();
        copy.Gains = Gains == null ? null : (int[])Gains.Clone();
        return copy;
    }

    public string ToText()
    {
        return string.Join(",", Sidetone[0], NoiseGate[0], Sidetone[1], NoiseGate[1], Mode) + (Sleep < 0 ? "" : "," + Sleep) + "|" + (Gains == null ? "" : string.Join(" ", Gains));
    }

    // Null when it isn't an A30 preset.
    public static A30Settings FromText(string text)
    {
        var sections = (text ?? "").Split('|');
        var parts = sections[0].Split(',');
        var values = new int[parts.Length];
        // The sixth, Turn off after, only when it was known.
        if (sections.Length != 2 || parts.Length < 5 || parts.Length > 6 || Enumerable.Range(0, parts.Length).Any(i => !int.TryParse(parts[i], out values[i]))) return null;
        return new A30Settings
        {
            Sidetone = new[] { values[0], values[2] }, NoiseGate = new[] { values[1], values[3] }, Mode = values[4],
            Sleep = parts.Length > 5 ? Math.Max(-1, Math.Min(255, values[5])) : -1,
            Gains = Centurion.GainsFrom(sections[1], -A30Protocol.MostGain, A30Protocol.MostGain, A30Protocol.Frequencies.Length)
        };
    }

    // With the volume and the mix, for settings.txt.
    public string ToMemory() { return Volume + "," + Mix + (OtherFeatureList ? ",other" : "") + ";" + ToText(); }

    public static A30Settings FromMemory(string text)
    {
        var parts = (text ?? "").Split(new[] { ';' }, 2);
        var settings = parts.Length == 2 ? FromText(parts[1]) : null;
        if (settings == null) return new A30Settings();
        var levels = parts[0].Split(',');
        int volume, mix;
        if (levels.Length >= 2 && int.TryParse(levels[0], out volume) && int.TryParse(levels[1], out mix))
        {
            settings.Volume = volume;
            settings.Mix = mix;
            settings.OtherFeatureList = levels.Length > 2;
        }
        return settings;
    }
}

class A30State
{
    public A30Settings Set;
    // Whether the headset said something since G-Lite started; else Set is from settings.txt.
    public bool Heard;
}

// The A30's 2.4 GHz dongle: Centurion in report F2, a header (Header) then `00 <feature index> <fn << 4 | swid> <parameters>`; the
// headset's own reports have another, `F2 00 00 0C 1E 82 40 00 00 F2 00 <length> 00 00 00`. It answers calls in it too.
class A30Dongle : Hidpp
{
    public const byte ReportId = 0xF2, LongReportId = 0xF3;
    public const int ReportLength = 47;
    const int PayloadAt = 15, LengthAt = 11, MostPayload = 32;
    readonly FileStream stream;
    readonly int outputLength;
    byte[] inputBuffer;
    Task<int> pending;

    // The features' indexes on firmware 1.0.59. A setting is only written once the headset sent an
    // event for it that reads as one from the same index (A30Protocol.Heard); the volume and the equalizer also once the others did
    // (TakesVolume, TakesEqualizer).
    static readonly int[] Features =
    {
        0x0000, 0x0001, 0x0104, 0x0100, 0x0101, 0x0601, 0x060B, 0x0200, 0x0604, 0x0608, 0x0609, 0x060A, 0x0108, 0x010A, 0x0201, 0x0004
    };

    protected A30Dongle() : base(false) { }

    public A30Dongle(string path) : base(false)
    {
        int page;
        Devices.ReadHidCaps(path, out page, out outputLength);
        var handle = Devices.Open(path);
        if (handle.IsInvalid) throw new IOException("Can't open the dongle (error " + Marshal.GetLastWin32Error() + ")");
        stream = new FileStream(handle, FileAccess.ReadWrite, 1, true);
    }

    public override void Dispose() { if (stream != null) stream.Dispose(); }

    public static int IndexOf(int feature) { return Array.IndexOf(Features, feature); }

    public static int FeatureAt(int index) { return index < Features.Length ? Features[index] : -1; }

    // How G HUB addresses a G735, whose dongle's reports are framed as the A30's (docs/research/a30.md). A real A30 answers it (#60).
    // astro-a30-port's header, `F2 00 01 1E 0C 82 40 00 00 F2 00 <length>`, had no effect on the 004F dongle in #60.
    static readonly byte[] Header = { ReportId, 0x01, 0x05, 0x1E, 0xFA, 0x82, 0x40, 0xCE, 0x00, 0x00, 0x00, MostPayload };
    // In the calls and their answers; 0 marks the headset's own events. Neither G HUB's (0D) nor the battery apps' (0B).
    public const byte SoftwareId = 0x0E;
    // In G-Lite's lookup for Turn off after: the report's lookups, whose answers come here too, may give the same index for another feature.
    public const byte SleepLookupId = 0x0C, EqualizerLookupId = 0x0A;
    const int AnswerMilliseconds = 700;

    public static byte[] Frame(byte featureIndex, int fn, params byte[] parameters)
    {
        if (parameters.Length + 3 > MostPayload) throw new ArgumentException("too long for the A30's report");
        var frame = new byte[ReportLength];
        Header.CopyTo(frame, 0);
        frame[PayloadAt + 1] = featureIndex;
        frame[PayloadAt + 2] = (byte)(fn << 4 | SoftwareId);
        parameters.CopyTo(frame, PayloadAt + 3);
        return frame;
    }

    // What the headset sent: `<feature index> <fn/swid> <parameters>`. Null for anything else, and for a message in several parts.
    public static byte[] Message(byte[] report)
    {
        if (report.Length < PayloadAt + 3 || report[0] != ReportId || report[3] != 0x0C || report[4] != 0x1E) return null;
        int length = report[LengthAt];
        if (length < 3 || PayloadAt + length > report.Length || report[PayloadAt] != 0x00) return null;
        return report.Skip(PayloadAt + 1).Take(length - 1).ToArray();
    }

    protected virtual void WriteFrame(byte[] frame)
    {
        var buffer = new byte[Math.Max(frame.Length, outputLength)];
        frame.CopyTo(buffer, 0);
        stream.Write(buffer, 0, buffer.Length);
    }

    // The answer to a question, `<feature index> <fn/swid> <values>`, or `FF <feature index> <fn/swid> <error>`; null for anything else.
    public static byte[] AnswerTo(byte[] question, byte[] report)
    {
        var message = Message(report);
        if (message == null) return null;
        int at = message[0] == 0xFF ? 1 : 0;
        return message.Length > at + 1 && message[at] == question[PayloadAt + 1] && message[at + 1] == question[PayloadAt + 2] ? message : null;
    }

    // The reports heard after a question, up to its answer.
    public List<byte[]> Ask(byte[] question)
    {
        WriteFrame(question);
        var heard = new List<byte[]>();
        var deadline = DateTime.UtcNow.AddMilliseconds(AnswerMilliseconds);
        while (heard.Count == 0 || AnswerTo(question, heard.Last()) == null)
        {
            var report = ReadFrame(deadline);
            if (report == null) break;
            heard.Add(report);
        }
        return heard;
    }

    protected virtual byte[] ReadFrame(DateTime deadline)
    {
        if (inputBuffer == null) inputBuffer = new byte[InputLength(stream.SafeFileHandle)];
        if (pending == null) pending = stream.ReadAsync(inputBuffer, 0, inputBuffer.Length);
        int milliseconds = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
        if (milliseconds <= 0 || Task.WaitAny(new Task[] { pending }, milliseconds) < 0) return null;
        CheckRead(pending);
        pending = null;
        return (byte[])inputBuffer.Clone();
    }

    protected override void Write(byte featureIndex, int fn, byte[] parameters)
    {
        var frame = Frame(featureIndex, fn, parameters);
        if (featureIndex == 0) frame[PayloadAt + 2] = (parameters[0] << 8 | parameters[1]) == A30Protocol.Equalizer ? EqualizerLookupId : SleepLookupId;
        WriteFrame(frame);
    }

    protected override byte[] Send(byte featureIndex, int fn, byte[] parameters)
    {
        if (featureIndex != 0 || fn != 0) throw new NotSupportedException("The A30's answers come as events (A30Page.Heard)");
        return new byte[] { (byte)Math.Max(0, IndexOf(parameters[0] << 8 | parameters[1])), 0 };
    }
}

static class A30Protocol
{
    public const int Battery = 0x0104, Volume = 0x0200, Equalizer = 0x0201, Sidetone = 0x0604, NoiseGate = 0x0608, Mix = 0x0609, Sleep = 0x0108;
    const int DeviceInfo = 0x0100, DeviceName = 0x0101;
    public const int MostVolume = 31, MostMix = 20, MostSidetone = 100, MostGain = 12;
    // The phone app's; the headset takes 1 to 255 (astro-a30-port).
    public static readonly int[] SleepMinutes = { 0, 15, 30, 60 };
    public const int Internal = 0, Boom = 1;
    public static readonly string[] GateNames = { "Off", "Night", "Home", "Tournament" };
    public static readonly int[] Frequencies = { 31, 63, 125, 250, 500 };
    // The equalizer modes the headset lists that the phone app names for it.
    public const int Custom = 0x04, Immersive = 0x80;
    public static readonly int[] Modes = { Custom, Immersive, 0x81 };
    public static readonly string[] ModeNames = { "Custom", "Immersive", "Footstep" };

    static string MemoryKey(string settingsKey) { return "heard." + settingsKey; }

    public static A30Settings Remembered(string settingsKey) { return A30Settings.FromMemory(Settings.Get(MemoryKey(settingsKey))); }

    public static void Remember(string settingsKey, A30Settings settings)
    {
        if (Settings.Get(MemoryKey(settingsKey)) != settings.ToMemory()) Settings.Set(MemoryKey(settingsKey), settings.ToMemory());
    }

    // The volume event `1F 01`, sent when the headset turns off (AstroA30Tray).
    public static bool TurnedOff(byte[] message)
    {
        return message.Length >= 4 && message[1] == 0x00 && A30Dongle.FeatureAt(message[0]) == Volume && message[2] == MostVolume && message[3] == 0x01;
    }

    // An event, or the answer to one of G-Lite's reads: both fn 0, with the same values.
    static bool Says(byte[] message) { return message[1] == 0x00 || message[1] == A30Dongle.SoftwareId; }

    public static bool IsEvent(byte[] message) { return message.Length > 1 && message[0] != 0 && message[0] != 0xFF && message[1] == 0; }

    // The feature of a setting the headset answers it took; 0 for any other message.
    public static int Taken(byte[] message)
    {
        return message.Length >= 2 && message[1] == (1 << 4 | A30Dongle.SoftwareId) ? Math.Max(0, A30Dongle.FeatureAt(message[0])) : 0;
    }

    // The feature of a setting the headset answers it refused; 0 for any other message.
    public static int Refused(byte[] message)
    {
        return message.Length >= 3 && message[0] == 0xFF && message[2] == (1 << 4 | A30Dongle.SoftwareId) ? Math.Max(0, A30Dongle.FeatureAt(message[1])) : 0;
    }

    // Asks where Turn off after is. Firmware update (0x010A) is next to it, so another firmware could have that at its index: it's read,
    // and can be set, only once the headset answered on this connection that it's at the known one (A30Page.sleepFound).
    public static void AskSleep(Hidpp hidpp) { hidpp.SendWithoutReply(0, 0, Sleep >> 8, Sleep & 0xFF); }

    // Once the timer is where it's known to be, so are the features before it: their values, and the battery's. The equalizer is after
    // firmware update, so it's looked up too.
    public static void ReadKnown(Hidpp hidpp)
    {
        foreach (int feature in new[] { Battery, Volume, Sidetone, NoiseGate, Mix, Sleep }) Read(hidpp, feature);
        hidpp.SendWithoutReply(0, 0, Equalizer >> 8, Equalizer & 0xFF);
    }

    static bool Finds(byte[] message, byte lookupId, int feature)
    {
        return message.Length > 2 && message[0] == 0 && message[1] == lookupId && message[2] == A30Dongle.IndexOf(feature);
    }

    // At another index, or no such feature (error 5).
    static bool FindsElsewhere(byte[] message, byte lookupId, int feature)
    {
        return message.Length > 2 && message[0] == 0 && message[1] == lookupId && message[2] != A30Dongle.IndexOf(feature)
            || message.Length > 3 && message[0] == 0xFF && message[1] == 0 && message[2] == lookupId && message[3] == 0x05;
    }

    public static bool SleepFound(byte[] message) { return Finds(message, A30Dongle.SleepLookupId, Sleep); }

    public static bool EqualizerFound(byte[] message) { return Finds(message, A30Dongle.EqualizerLookupId, Equalizer); }

    // The feature list isn't the known one.
    public static bool ListDiffers(byte[] message)
    {
        return FindsElsewhere(message, A30Dongle.SleepLookupId, Sleep) || FindsElsewhere(message, A30Dongle.EqualizerLookupId, Equalizer);
    }

    // What the headset says into each of targets. Returns the feature's id, or 0 for one that isn't a setting or doesn't read as one.
    public static int Heard(byte[] message, params A30Settings[] targets)
    {
        if (message.Length < 3 || !Says(message)) return 0;
        int feature = A30Dongle.FeatureAt(message[0]);
        var values = message.Skip(2).ToArray();
        switch (feature)
        {
            case Volume:
                // Turning off gives no level, but shows that the volume is at this index: one report had no other volume event (#60).
                if (TurnedOff(message))
                {
                    foreach (var target in targets) if (target.Volume == -1) target.Volume = A30Settings.LevelNotSaid;
                    return feature;
                }
                if (values.Length < 2 || values[1] != 0 || values[0] > MostVolume) return 0;
                foreach (var target in targets) target.Volume = values[0];
                return feature;
            case Mix:
                if (values[0] > MostMix) return 0;
                foreach (var target in targets) target.Mix = values[0];
                return feature;
            case Sidetone:
            case NoiseGate:
                // `<count>`, then `<microphone> <value>` each.
                int count = values[0], most = feature == Sidetone ? MostSidetone : GateNames.Length - 1;
                if (count < 1 || count > 2 || values.Length < 1 + 2 * count
                    || Enumerable.Range(0, count).Any(i => values[1 + 2 * i] > Boom || values[2 + 2 * i] > most)) return 0;
                foreach (var target in targets)
                    for (int i = 0; i < count; i++) (feature == Sidetone ? target.Sidetone : target.NoiseGate)[values[1 + 2 * i]] = values[2 + 2 * i];
                return feature;
            case Sleep:
                foreach (var target in targets) target.Sleep = values[0];
                return feature;
            case Equalizer:
                // `<mode>`, then each band's gain in tenths of a dB, signed.
                if (values.Length < 1 + Frequencies.Length) return 0;
                var gains = Enumerable.Range(1, Frequencies.Length).Select(i => (int)Math.Round((sbyte)values[i] / 10.0)).ToArray();
                if (gains.Any(gain => Math.Abs(gain) > MostGain)) return 0;
                foreach (var target in targets)
                {
                    target.Mode = values[0];
                    if (values[0] == Custom) target.Gains = (int[])gains.Clone();
                }
                return feature;
        }
        return 0;
    }

    // `<percent> <percent in tens> <state>`, 1 to 3 charging or full. The last one stands for the scan too, which can't ask.
    static volatile FoundDevice lastBattery = new FoundDevice();

    public static FoundDevice LastBattery { get { return lastBattery; } }

    public static void ForgetBattery() { lastBattery = new FoundDevice(); }

    // The battery in an event or an answer, -1 once the headset turned off; null for another event.
    public static FoundDevice BatteryHeard(byte[] message)
    {
        if (message.Length < 4 || !Says(message)) return null;
        if (TurnedOff(message)) return lastBattery = new FoundDevice();
        if (A30Dongle.FeatureAt(message[0]) != Battery || message.Length < 5 || message[2] > 100) return null;
        return lastBattery = new FoundDevice { Battery = message[2], Charging = message[4] >= 1 && message[4] <= 3 };
    }

    // Each feature's last event and its time, for a report: not the serial's or the name's. Turning off is kept apart from the volume.
    static readonly SortedDictionary<int, string> lastEvents = new SortedDictionary<int, string>();

    static bool IsPrivate(byte[] message)
    {
        int feature = A30Dongle.FeatureAt(message[0]);
        return feature == DeviceInfo || feature == DeviceName;
    }

    public static void Keep(byte[] message)
    {
        if (IsPrivate(message)) return;
        lock (lastEvents)
            lastEvents[message[0] << 9 | message[1] << 1 | (TurnedOff(message) ? 1 : 0)] = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                + "  " + Centurion.Hex(message, 16);
    }

    // The dongle's reports that aren't a whole message from the headset: how many, and the last one's header.
    static int unread;
    static string lastUnread;

    public static void KeepUnread(byte[] report)
    {
        lock (lastEvents) { unread++; lastUnread = Centurion.Hex(report, 12); }
    }

    public static string Report()
    {
        var text = new StringBuilder();
        text.AppendLine();
        text.AppendLine("Last event of each feature since G-Lite started: <UTC time>  <feature index> <fn/swid> <values> (swid E, C or A: an answer to G-Lite, FF first: refused)");
        lock (lastEvents)
        {
            if (lastEvents.Count == 0) text.AppendLine("none: turn the headset off and on, then make the report again");
            foreach (var line in lastEvents.Values) text.AppendLine(line);
            text.AppendLine("reports not understood: " + unread + (unread == 0 ? "" : ", the last one's header " + lastUnread));
        }
        return text.ToString();
    }

    // For the report: whether the headset answers. Questions which only read: where the battery feature is, then its level, and if it
    // answered, the same for each setting. One at another index than the known one isn't read: its answer could pass for the setting
    // of that index (Heard), which could then be written.
    public static string Questions(Func<A30Dongle> open)
    {
        var text = new StringBuilder();
        text.AppendLine();
        text.AppendLine("Questions, which only read, asked as G HUB asks a G735, and what was heard after each");
        try
        {
            using (var dongle = open())
            {
                var batteryIndex = AskIndex(text, dongle, Battery);
                byte[] level = null;
                if (batteryIndex == null || IsAt(batteryIndex, Battery)) level = AskValue(text, dongle, Battery);
                if (batteryIndex == null && level == null) return text.ToString();
                foreach (int feature in new[] { Volume, Sidetone, NoiseGate, Mix, Equalizer, Sleep })
                    if (IsAt(AskIndex(text, dongle, feature), feature)) AskValue(text, dongle, feature);
            }
        }
        catch (IOException ex) { text.AppendLine("failed: " + ex.Message); }
        return text.ToString();
    }

    static byte[] AskIndex(StringBuilder text, A30Dongle dongle, int feature)
    {
        return Ask(text, dongle, feature.ToString("X4") + " index", A30Dongle.Frame(0, 0, (byte)(feature >> 8), (byte)feature));
    }

    static byte[] AskValue(StringBuilder text, A30Dongle dongle, int feature)
    {
        return Ask(text, dongle, feature.ToString("X4") + " value", A30Dongle.Frame((byte)A30Dongle.IndexOf(feature), 0));
    }

    static bool IsAt(byte[] indexAnswer, int feature)
    {
        return indexAnswer != null && indexAnswer[0] == 0 && indexAnswer.Length > 2 && indexAnswer[2] == A30Dongle.IndexOf(feature);
    }

    static byte[] Ask(StringBuilder text, A30Dongle dongle, string what, byte[] question)
    {
        text.AppendLine(what + ": asked " + Centurion.Hex(question, 20));
        var heard = dongle.Ask(question);
        foreach (var report in heard)
        {
            // A part of a longer message may hold the name: only its header.
            var message = A30Dongle.Message(report);
            if (message == null || !IsPrivate(message)) text.AppendLine("  heard " + Centurion.Hex(report, message == null ? 12 : 32));
        }
        var answer = heard.Count == 0 ? null : A30Dongle.AnswerTo(question, heard.Last());
        text.AppendLine(answer == null ? "  no answer" : answer[0] == 0xFF ? "  answered, an error" : "  answered");
        return answer;
    }

    // Its answer comes as an event does.
    public static void Read(Hidpp hidpp, int feature) { hidpp.SendWithoutReply(hidpp.FeatureIndex(feature), 0); }

    static void Set(Hidpp hidpp, int feature, params byte[] parameters) { hidpp.SendWithoutReply(hidpp.FeatureIndex(feature), 1, parameters); }

    static void SetEqualizer(Hidpp hidpp, int mode, int[] gains)
    {
        Set(hidpp, Equalizer, new[] { (byte)mode }
            .Concat(Frequencies.Select((frequency, i) => (byte)(mode == Custom && gains != null ? gains[i] * 10 : 0))).ToArray());
    }

    // Writes, of what the headset has said it holds (and a volume and equalizer it takes), what differs from sent, and all that preset holds (null without one): sent may
    // be wrong, as a write made while the headset was off is lost. Returns the features written.
    public static HashSet<int> Write(Hidpp hidpp, A30Settings want, A30Settings sent, A30Settings preset)
    {
        var written = new HashSet<int>();
        if (sent.TakesVolume && want.Volume >= 0 && want.Volume != sent.Volume) { Set(hidpp, Volume, (byte)want.Volume); written.Add(Volume); }
        if (sent.Mix >= 0 && want.Mix >= 0 && want.Mix != sent.Mix) { Set(hidpp, Mix, (byte)want.Mix); written.Add(Mix); }
        for (int microphone = 0; microphone < 2; microphone++)
        {
            if (sent.Sidetone[microphone] >= 0 && want.Sidetone[microphone] >= 0 && (want.Sidetone[microphone] != sent.Sidetone[microphone]
                || preset != null && preset.Sidetone[microphone] >= 0))
            {
                Set(hidpp, Sidetone, (byte)microphone, (byte)want.Sidetone[microphone]);
                written.Add(Sidetone);
            }
            if (sent.NoiseGate[microphone] >= 0 && want.NoiseGate[microphone] >= 0 && (want.NoiseGate[microphone] != sent.NoiseGate[microphone]
                || preset != null && preset.NoiseGate[microphone] >= 0))
            {
                Set(hidpp, NoiseGate, (byte)microphone, (byte)want.NoiseGate[microphone]);
                written.Add(NoiseGate);
            }
        }
        if (sent.Sleep >= 0 && (want.Sleep != sent.Sleep || preset != null && preset.Sleep >= 0))
        {
            // The minutes twice, as the phone app sends them (astro-a30-port).
            Set(hidpp, Sleep, (byte)want.Sleep, (byte)want.Sleep);
            written.Add(Sleep);
        }
        // A mode of another app's (Other) isn't written back.
        bool again = preset != null && preset.Mode >= 0 && Modes.Contains(want.Mode);
        if (!sent.TakesEqualizer || want.Mode < 0 || !again && SameEqualizer(want, sent)) return written;
        // The phone app goes through Immersive to reach Custom.
        if (want.Mode == Custom && (again || sent.Mode != Custom))
        {
            SetEqualizer(hidpp, Immersive, null);
            System.Threading.Thread.Sleep(100);
        }
        SetEqualizer(hidpp, want.Mode, want.Gains);
        written.Add(Equalizer);
        return written;
    }

    static bool SameEqualizer(A30Settings one, A30Settings other)
    {
        return one.Mode == other.Mode && (one.Mode != Custom || Centurion.SameGains(one.Gains, other.Gains));
    }

    public static void Copy(A30Settings from, A30Settings to, int feature)
    {
        var copy = from.Clone();
        switch (feature)
        {
            case Volume: to.Volume = copy.Volume; break;
            case Mix: to.Mix = copy.Mix; break;
            case Sidetone: to.Sidetone = copy.Sidetone; break;
            case NoiseGate: to.NoiseGate = copy.NoiseGate; break;
            case Sleep: to.Sleep = copy.Sleep; break;
            case Equalizer: to.Mode = copy.Mode; to.Gains = copy.Gains; break;
        }
    }

    public static bool Same(A30Settings one, A30Settings other, int feature)
    {
        switch (feature)
        {
            case Volume: return one.Volume == other.Volume;
            case Mix: return one.Mix == other.Mix;
            case Sidetone: return one.Sidetone.SequenceEqual(other.Sidetone);
            case NoiseGate: return one.NoiseGate.SequenceEqual(other.NoiseGate);
            case Sleep: return one.Sleep == other.Sleep;
        }
        return SameEqualizer(one, other);
    }
}
