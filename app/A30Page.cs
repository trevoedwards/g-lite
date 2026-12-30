using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;

// The ASTRO A30, through its 2.4 GHz dongle (A30Protocol over A30Dongle). Its answers come as its events do (Heard): it says its settings
// when asked and when they change, and what it said last, or was sent since, is kept in settings.txt for when it's off. A setting can
// be changed once it has been heard; the volume and the equalizer sometimes before (A30Settings.TakesVolume, TakesEqualizer).
class A30Page : CenturionPage<A30Settings, A30State>
{
    static readonly string[] MicrophoneNames = { "Internal", "Boom" };
    readonly RoundedBox headset, equalizer;
    readonly RowText volumeText, mixText, modeText;
    readonly Slider volume, mix;
    readonly Label volumeValue, mixValue;
    readonly Dropdown mode;
    // The headset said on this connection that its timer is at the known index: until then it's neither shown nor written, also when it's
    // remembered, since firmware update may be there after an update.
    volatile bool sleepFound;
    // Asked since the headset turned off.
    bool sleepAsked;
    readonly RowText sleepText;
    readonly Dropdown sleep;
    int[] sleepMinutes = A30Protocol.SleepMinutes;
    // By microphone.
    readonly RowText[] sideTexts = new RowText[2], gateTexts = new RowText[2];
    readonly Slider[] sidetones = new Slider[2];
    readonly Label[] sideValues = new Label[2];
    readonly Dropdown[] gates = new Dropdown[2];
    // Hidden while a preset without bands plays.
    readonly int[] bandRows = new int[A30Protocol.Frequencies.Length];
    readonly RowText[] bandTexts = new RowText[A30Protocol.Frequencies.Length];
    readonly Slider[] bands = new Slider[A30Protocol.Frequencies.Length];
    readonly Label[] bandValues = new Label[A30Protocol.Frequencies.Length];
    // The features written that no event or answer has shown since, with the settings before the first of those writes.
    readonly Dictionary<int, A30Settings> unconfirmed = new Dictionary<int, A30Settings>();
    // What the headset refused, until the next change.
    volatile string refusal;
    // A preset picked, until it's sent.
    volatile A30Settings presetToSend;
    // The last event of each feature index since the last read began: the read's copy may be older.
    readonly Dictionary<int, byte[]> heardSinceRead = new Dictionary<int, byte[]>();
    // The volume wheel sends an event a step: settings.txt is written once they stop.
    readonly Timer rememberLater = new Timer { Interval = 1000 };

    public A30Page(FoundDevice found, Hidpp fake) : base(found, fake, "", "")
    {
        rememberLater.Tick += (s, e) => { if (Queue.IsCompleted) RememberNow(); };
        Label heading;
        headset = rows.Section("Headset", out heading);
        volume = AddBand(headset, "Volume", A30Protocol.MostVolume, value =>
        {
            if (!current.TakesVolume) return false;
            current.Volume = value;
            return true;
        }, out volumeText, out volumeValue);
        volumeText.Title.Text = "Volume";
        mix = AddBand(headset, "Game and voice", A30Protocol.MostMix, value =>
        {
            if (current.Mix < 0) return false;
            current.Mix = value;
            return true;
        }, out mixText, out mixValue);
        mixText.Title.Text = "Game and voice";
        int sleepRow = rows.Row(headset);
        sleepText = Rows.Row(headset, sleepRow, "Turn off after", "");
        sleep = Rows.Dropdown(headset, sleepRow, "Turn off after");
        sleep.Picked += index => { current.Sleep = sleepMinutes[index]; Changed(true); };

        AddMicrophone(A30Protocol.Boom);
        AddMicrophone(A30Protocol.Internal);

        equalizer = rows.Section("Equalizer", out heading);
        int modeRow = rows.Row(equalizer);
        modeText = Rows.Row(equalizer, modeRow, "Preset", "");
        mode = Rows.Dropdown(equalizer, modeRow, "Equalizer preset");
        mode.Picked += index =>
        {
            if (index >= A30Protocol.Modes.Length) return;
            current.Mode = A30Protocol.Modes[index];
            if (current.Mode == A30Protocol.Custom && current.Gains == null) current.Gains = new int[bands.Length];
            Changed(true);
        };
        for (int i = 0; i < bands.Length; i++)
        {
            int band = i;
            var frequency = HeadsetPage.FrequencyText(A30Protocol.Frequencies[i]);
            // AddBand makes the next row.
            bandRows[i] = (i + 1) * Ui.RowHeight;
            bands[i] = AddBand(equalizer, frequency, 2 * A30Protocol.MostGain, value =>
            {
                if (current.Gains == null) return false;
                current.Gains[band] = value - A30Protocol.MostGain;
                return true;
            }, out bandTexts[i], out bandValues[i]);
            bandTexts[i].Title.Text = frequency;
        }
        RefreshControls();
        ShowBatteryHint();
    }

    public override void SetFound(FoundDevice device)
    {
        base.SetFound(device);
        ShowBatteryHint();
    }

    // Asked with the settings; then the headset sends it when it changes or its cable is plugged in.
    void ShowBatteryHint() { SubtitleNote(null, found.Battery < 0 ? "Battery shows once the headset answers" : ""); }

    void AddMicrophone(int microphone)
    {
        Label heading;
        string name = MicrophoneNames[microphone];
        var box = rows.Section(name + " microphone", out heading);
        sidetones[microphone] = AddBand(box, name + " sidetone", A30Protocol.MostSidetone, value =>
        {
            if (current.Sidetone[microphone] < 0) return false;
            current.Sidetone[microphone] = value;
            return true;
        }, out sideTexts[microphone], out sideValues[microphone]);
        sideTexts[microphone].Title.Text = "Sidetone";
        int gateRow = rows.Row(box);
        gateTexts[microphone] = Rows.Row(box, gateRow, "Noise gate", "");
        var gate = gates[microphone] = Rows.Dropdown(box, gateRow, name + " noise gate");
        gate.Items.AddRange(A30Protocol.GateNames);
        gate.Picked += index => { current.NoiseGate[microphone] = index; Changed(true); };
    }

    void RememberNow()
    {
        rememberLater.Stop();
        A30Protocol.Remember(found.SettingsKey, sent);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (rememberLater.Enabled) RememberNow();
            rememberLater.Dispose();
        }
        base.Dispose(disposing);
    }

    // The headset's answer to AskSleep has the rest read (Heard). After the load, which a failure of it doesn't stop.
    public override void Load()
    {
        sleepFound = false;
        base.Load();
        AskHeadset();
    }

    // What was heard last: the headset's answers come as events do.
    protected override A30State ReadDevice(Hidpp hidpp)
    {
        lock (heardSinceRead) heardSinceRead.Clear();
        return new A30State { Set = rememberLater.Enabled ? sent.Clone() : A30Protocol.Remembered(found.SettingsKey), Heard = state != null && state.Heard };
    }

    protected override A30Settings SettingsOf(A30State read)
    {
        lock (heardSinceRead)
            foreach (var message in heardSinceRead.Values)
            {
                A30Protocol.Heard(message, read.Set);
                if (!A30Protocol.TurnedOff(message)) read.Heard = true;
            }
        return read.Set;
    }

    // After the event is in the settings, so that a read clearing it has it.
    // Turning off is kept apart, so that it doesn't replace a volume.
    void KeepForRead(byte[] message) { lock (heardSinceRead) heardSinceRead[A30Protocol.TurnedOff(message) ? -1 : message[0]] = message; }

    protected override void WriteDevice(Hidpp hidpp, A30State deviceState, A30Settings want, A30Settings last)
    {
        var preset = presetToSend;
        presetToSend = null;
        refusal = null;
        var known = last.Clone();
        if (!sleepFound) known.Sleep = -1;
        var written = A30Protocol.Write(hidpp, want, known, preset);
        lock (unconfirmed) foreach (int feature in written) if (!unconfirmed.ContainsKey(feature)) unconfirmed.Add(feature, last);
        A30Protocol.Remember(found.SettingsKey, want);
    }

    protected override void KeepHeld(A30Settings want)
    {
        if (volume.Dragging) want.Volume = sent.Volume;
        if (mix.Dragging) want.Mix = sent.Mix;
        for (int i = 0; i < 2; i++) if (sidetones[i].Dragging) want.Sidetone[i] = sent.Sidetone[i];
        if (bands.Any(band => band.Dragging)) want.Gains = sent.Gains == null ? null : (int[])sent.Gains.Clone();
    }

    protected override bool Unanswered
    {
        get
        {
            return current.Volume < 0 && current.Mix < 0 && current.Mode < 0 && current.Sidetone.All(level => level < 0)
                && current.NoiseGate.All(gate => gate < 0);
        }
    }

    protected override void ClearStatus()
    {
        if (state == null) base.ClearStatus();
        else if (refusal != null) ShowError(refusal);
        else if (Unanswered && current.OtherFeatureList) ShowStatus("G-Lite doesn't know this headset's firmware: a report helps", true);
        else if (Unanswered) ShowStatus("Turn the headset on: its settings show once it answers", true);
        else
        {
            bool waits;
            lock (unconfirmed) waits = unconfirmed.Count > 0;
            bool someUnknown = current.Volume < 0 || current.Mix < 0 || !Knows(current, A30Protocol.Sidetone)
                || !Knows(current, A30Protocol.NoiseGate) || !Knows(current, A30Protocol.Equalizer);
            ShowStatus(waits || current.ToMemory() != sent.ToMemory() ? "Sent to the headset, waiting for it to confirm"
                : someUnknown && current.TakesVolume && current.TakesEqualizer ? "Some settings aren't known, but can be changed"
                : someUnknown ? "Turn the headset off and on: some settings aren't known yet"
                : state.Heard ? "Matches the headset" : "As last heard from the headset, or sent to it");
        }
    }

    // A volume or an equalizer that wasn't known has nothing to go back to: it stays.
    protected override void Revert()
    {
        if (stored != null && stored.Volume < 0) stored.Volume = current.Volume;
        if (stored != null && stored.Mode < 0)
        {
            stored.Mode = current.Mode;
            stored.Gains = current.Gains;
        }
        base.Revert();
    }

    protected override string MoreReport() { return A30Protocol.Report() + A30Protocol.Questions(() => new A30Dongle(found.Path)); }

    // Only what the preset holds counts, and the timer when it can be set.
    protected override bool Matches(string text)
    {
        var preset = A30Settings.FromText(text);
        if (preset == null) return false;
        var shown = current.Clone();
        for (int i = 0; i < 2; i++)
        {
            if (preset.Sidetone[i] < 0) shown.Sidetone[i] = -1;
            if (preset.NoiseGate[i] < 0) shown.NoiseGate[i] = -1;
        }
        if (preset.Mode < 0) { shown.Mode = -1; shown.Gains = preset.Gains; }
        if (preset.Sleep < 0 || !sleepFound) shown.Sleep = preset.Sleep = -1;
        return shown.ToText() == preset.ToText();
    }

    // A preset sets only what can be changed.
    protected override void ApplyPreset(string text)
    {
        var preset = A30Settings.FromText(text);
        if (preset == null || state == null) return;
        var next = current.Clone();
        for (int i = 0; i < 2; i++)
        {
            if (next.Sidetone[i] >= 0 && preset.Sidetone[i] >= 0) next.Sidetone[i] = Math.Min(A30Protocol.MostSidetone, preset.Sidetone[i]);
            if (next.NoiseGate[i] >= 0 && preset.NoiseGate[i] >= 0 && preset.NoiseGate[i] < A30Protocol.GateNames.Length)
                next.NoiseGate[i] = preset.NoiseGate[i];
        }
        if (sleepFound && next.Sleep >= 0 && preset.Sleep >= 0) next.Sleep = preset.Sleep;
        if (next.TakesEqualizer && A30Protocol.Modes.Contains(preset.Mode) && (preset.Mode != A30Protocol.Custom || preset.Gains != null))
        {
            next.Mode = preset.Mode;
            if (preset.Gains != null) next.Gains = (int[])preset.Gains.Clone();
        }
        presetToSend = preset;
        current = next;
        Changed(true);
    }

    static string MixText(int value)
    {
        int middle = A30Protocol.MostMix / 2;
        return value == middle ? "Even" : value > middle ? "Game +" + (value - middle) : "Voice +" + (middle - value);
    }

    // A setting the headset hasn't said yet is off, and its row says why.
    void ShowRow(RowText text, bool known)
    {
        text.Enable(known);
        text.Hint.Text = known || state == null ? "" : "Waiting for an answer from the headset";
    }

    void ShowSlider(Slider slider, RowText text, Label valueLabel, bool known, int value, string valueText)
    {
        ShowRow(text, known);
        slider.Enabled = known;
        if (known && !slider.Dragging) slider.Value = value;
        valueLabel.Text = known ? valueText : "";
        slider.Invalidate();
    }

    protected override void RefreshControls()
    {
        loading = true;
        bool ready = state != null, custom = ready && current.Mode == A30Protocol.Custom && current.Gains != null;
        foreach (int row in bandRows) rows.ShowRow(equalizer, row, custom || !ready || current.Mode < 0);
        bool hasSleep = ready && sleepFound && current.Sleep >= 0;
        ShowRow(sleepText, hasSleep);
        sleepMinutes = FillSleep(sleep, A30Protocol.SleepMinutes, current.Sleep, hasSleep);
        FitBody(rows.Place(Scaled, true));

        ShowSlider(volume, volumeText, volumeValue, ready && current.TakesVolume, Math.Max(0, current.Volume),
            current.Volume < 0 ? "Not known" : current.Volume + " of " + A30Protocol.MostVolume);
        ShowSlider(mix, mixText, mixValue, ready && current.Mix >= 0, current.Mix, MixText(current.Mix));
        for (int i = 0; i < 2; i++)
        {
            int level = current.Sidetone[i];
            ShowSlider(sidetones[i], sideTexts[i], sideValues[i], ready && level >= 0, level, level == 0 ? "Off" : level + "%");
            bool hasGate = ready && current.NoiseGate[i] >= 0;
            ShowRow(gateTexts[i], hasGate);
            gates[i].Enabled = hasGate;
            gates[i].Index = hasGate ? current.NoiseGate[i] : -1;
            gates[i].Invalidate();
        }
        bool hasMode = ready && current.TakesEqualizer;
        int picked = Array.IndexOf(A30Protocol.Modes, current.Mode);
        ShowRow(modeText, hasMode);
        mode.Items.Clear();
        mode.Items.AddRange(A30Protocol.ModeNames);
        // Other: one set by another app.
        if (hasMode && picked < 0) mode.Items.Add(current.Mode < 0 ? "Not known" : "Other");
        mode.Enabled = hasMode;
        mode.Index = !hasMode ? -1 : picked < 0 ? mode.Items.Count - 1 : picked;
        mode.Invalidate();
        for (int i = 0; i < bands.Length; i++)
        {
            int gain = custom ? current.Gains[i] : 0;
            bandTexts[i].Enable(custom);
            bands[i].Enabled = custom;
            if (!bands[i].Dragging) bands[i].Value = gain + A30Protocol.MostGain;
            bandValues[i].Text = !custom ? "" : (gain > 0 ? "+" : "") + gain + " dB";
            bands[i].Invalidate();
        }
        loading = false;
    }

    static bool Knows(A30Settings settings, int feature)
    {
        return feature == A30Protocol.Sidetone ? settings.Sidetone.All(level => level >= 0)
            : feature == A30Protocol.NoiseGate ? settings.NoiseGate.All(gate => gate >= 0)
            : feature == A30Protocol.Sleep ? settings.Sleep >= 0
            : feature == A30Protocol.Equalizer && settings.Mode >= 0;
    }

    static string NameOf(int feature)
    {
        return feature == A30Protocol.Volume ? "volume" : feature == A30Protocol.Mix ? "game and voice mix" : feature == A30Protocol.Sidetone ? "sidetone"
            : feature == A30Protocol.NoiseGate ? "noise gate" : feature == A30Protocol.Sleep ? "Turn off after time" : "equalizer";
    }

    // The answer to a write. A refused one puts back what was there before and asks for what the headset holds: of two writes of one
    // feature (each microphone, Immersive then Custom), one may have been taken.
    void Answered(int feature, bool refused)
    {
        if (state == null || !A30Protocol.Same(current, sent, feature)) return;
        A30Settings before;
        lock (unconfirmed)
        {
            if (unconfirmed.TryGetValue(feature, out before)) unconfirmed.Remove(feature);
        }
        // Read again: a value read before the write may have come after it, and been taken for the new one.
        if (feature == A30Protocol.Sleep ? sleepFound : feature != A30Protocol.Equalizer || current.TakesEqualizer)
            RunIfOpen(hidpp => A30Protocol.Read(hidpp, feature));
        if (before == null) return;
        state.Heard = true;
        if (refused)
        {
            refusal = "The headset refused the " + NameOf(feature);
            A30Protocol.Copy(before, current, feature);
            A30Protocol.Copy(before, sent, feature);
            rememberLater.Stop();
            rememberLater.Start();
            RefreshControls();
            Edited();
        }
        ClearStatus();
    }

    // What the headset says: its events, on connecting or after its wheel and buttons, and its answers. Its first event, and the noise
    // gate's, which comes when it connects, have it asked for the rest: it may have been off when the screen asked.
    public void Heard(byte[] message)
    {
        bool turnedOff = A30Protocol.TurnedOff(message), timerFound = A30Protocol.SleepFound(message);
        if (turnedOff || timerFound || A30Protocol.ListDiffers(message))
        {
            sleepFound = timerFound;
            if (turnedOff) sleepAsked = false;
            RefreshControls();
        }
        if (timerFound)
        {
            RunIfOpen(A30Protocol.ReadKnown);
            return;
        }
        Receive(message);
        if (state == null || turnedOff || !A30Protocol.IsEvent(message)) return;
        if ((sleepFound || sleepAsked) && A30Dongle.FeatureAt(message[0]) != A30Protocol.NoiseGate) return;
        sleepAsked = true;
        AskHeadset();
    }

    // Again on a new connection if the one open was dead, as after the dongle was replugged.
    void AskHeadset() { RunOnDevice(A30Protocol.AskSleep, null, message => RunOnDevice(A30Protocol.AskSleep, null, again => { })); }

    // Messages wait, in order, until the changes queued before are sent.
    readonly List<byte[]> waiting = new List<byte[]>();

    internal override bool Busy { get { return base.Busy || waiting.Count > 0; } }

    void Receive(byte[] message)
    {
        if (!Wanted(message)) return;
        if (!IsHandleCreated || waiting.Count == 0 && Queue.IsCompleted)
        {
            Take(message);
            return;
        }
        waiting.Add(message);
        if (waiting.Count == 1) TakeLater();
    }

    void TakeLater() { Queue.ContinueWith(_ => { if (IsHandleCreated) BeginInvoke((Action)TakeWaiting); }); }

    void TakeWaiting()
    {
        while (waiting.Count > 0)
        {
            if (!Queue.IsCompleted)
            {
                TakeLater();
                return;
            }
            var message = waiting[0];
            waiting.RemoveAt(0);
            if (Wanted(message)) Take(message);
        }
    }

    // Not a value of a setting being changed, since it may be older, nor the timer's before it's known where it is.
    bool Wanted(byte[] message)
    {
        // An answer to a write can come before the end of the send that makes current and sent the same: Answered looks after it.
        if (A30Protocol.EqualizerFound(message) || A30Protocol.ListDiffers(message)
            || A30Protocol.Taken(message) != 0 || A30Protocol.Refused(message) != 0) return true;
        int feature = A30Protocol.Heard(message);
        if (feature == 0 || feature == A30Protocol.Sleep && !sleepFound) return false;
        return state == null || !(A30Protocol.TurnedOff(message) && current.Volume != -1) && A30Protocol.Same(current, sent, feature);
    }

    void Take(byte[] message)
    {
        if (A30Protocol.EqualizerFound(message))
        {
            if (state != null)
            {
                current.OtherFeatureList = sent.OtherFeatureList = stored.OtherFeatureList = false;
                RefreshControls();
            }
            RunIfOpen(hidpp => A30Protocol.Read(hidpp, A30Protocol.Equalizer));
            return;
        }
        if (A30Protocol.ListDiffers(message))
        {
            // Another firmware: what was known of the timer goes, and the equalizer, after it in the list, waits for its own event.
            if (state == null || current.OtherFeatureList) return;
            lock (unconfirmed) { unconfirmed.Remove(A30Protocol.Sleep); unconfirmed.Remove(A30Protocol.Equalizer); }
            Learn(() =>
            {
                foreach (var settings in new[] { current, stored, sent })
                {
                    settings.Sleep = settings.Mode = -1;
                    settings.OtherFeatureList = true;
                }
            });
            RememberNow();
            RefreshControls();
            Edited();
            ClearStatus();
            return;
        }
        int taken = A30Protocol.Taken(message), refused = A30Protocol.Refused(message);
        if (taken != 0 || refused != 0)
        {
            Answered(taken != 0 ? taken : refused, refused != 0);
            return;
        }
        int feature = A30Protocol.Heard(message);
        if (state == null)
        {
            var remembered = A30Protocol.Remembered(found.SettingsKey);
            A30Protocol.Heard(message, remembered);
            A30Protocol.Remember(found.SettingsKey, remembered);
            KeepForRead(message);
            return;
        }
        if (!A30Protocol.TurnedOff(message))
        {
            state.Heard = true;
            lock (unconfirmed) unconfirmed.Remove(feature);
        }
        // Revert keeps the wheel's and the buttons' changes, and undoes only G-Lite's.
        if (!Unsaved || !Knows(stored, feature) || A30Protocol.Same(current, stored, feature)) A30Protocol.Heard(message, stored);
        if (Knows(current, feature)) A30Protocol.Heard(message, current, sent);
        else Learn(() => A30Protocol.Heard(message, current, sent));
        rememberLater.Stop();
        rememberLater.Start();
        KeepForRead(message);
        RefreshControls();
        Edited();
        ClearStatus();
    }
}
