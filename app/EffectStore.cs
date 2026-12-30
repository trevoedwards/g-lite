using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

// Each LED's colours kept on a G502 X PLUS, as an effect of one frame in one of its six slots, which a profile plays
// (docs/research/stored-effects.md). The upload goes through 0x00D0, the firmware update's feature: its first byte says which part of
// the mouse is written, so only the slots' own entities, checked on the mouse each time, are ever sent.
static class EffectStore
{
    public const int Slots = 6, Leds = 8;
    // Entities 2 to 7, G HUB's table for this mouse. 0 and 1 are its firmware; 8 to 11 are type 8 too, but hold Logitech's effects.
    const int FirstEntity = 2;
    const byte EffectEntity = 8, StoredEffect = 0x0C;
    const int NameLength = 32, IdLength = 16, BodyLength = 256, PacketLength = 16;
    const string Name = "G-Lite", IdTail = "G-Lite LEDs\0";
    // While a save uploads: quitting waits longer for it (MainWindow.HandBack), as the opening's event alone may take 10 s.
    public static volatile bool Saving;
    // The colours follow the name and its zero, inside the 32 bytes the mouse gives back: the frame itself can't be read.
    const int ColorsAt = 7;

    class Slot
    {
        public bool Used, Empty;
        public byte[] Name, Id;
        // The id too: another program's effect could have the name.
        public bool Own
        {
            get
            {
                return Name.Take(ColorsAt).SequenceEqual(Encoding.ASCII.GetBytes(EffectStore.Name + "\0"))
                    && Id.Skip(4).SequenceEqual(Encoding.ASCII.GetBytes(IdTail));
            }
        }
    }

    // Whether the mouse has the upload's feature and all six slots where G HUB's table has them.
    public static bool Present(Hidpp hidpp)
    {
        try
        {
            hidpp.FeatureIndex(0x00D0);
            return Enumerable.Range(0, Slots).All(slot => IsSlot(hidpp, slot));
        }
        catch (NotSupportedException) { return false; }
        catch (HidppError) { return false; }
    }

    static bool IsSlot(Hidpp hidpp, int slot)
    {
        return hidpp.Call(hidpp.FeatureIndex(0x0003), 1, (byte)(FirstEntity + slot))[0] == EffectEntity;
    }

    static Slot Read(Hidpp hidpp, int slot)
    {
        byte feature = hidpp.FeatureIndex(0x8071);
        var pages = new List<byte[]>();
        for (int page = 0; page < 7; page++)
        {
            var reply = hidpp.Call(feature, 0, 0xFF, 0x01, 0x01, (byte)slot, (byte)page);
            if (reply[0] != 0xFF || reply[1] != 0x01 || reply[2] != 0x01) throw new RefusedException("The mouse's effect slots couldn't be read");
            pages.Add(reply.Skip(5).ToArray());
        }
        var read = new Slot
        {
            Used = pages[0][0] == 1,
            Id = pages[2].Concat(pages[3]).Take(IdLength).ToArray(),
            Name = pages[4].Concat(pages[5]).Concat(pages[6]).Take(NameLength).ToArray()
        };
        // Some of Logitech's effects answer that they aren't used, so an empty slot must have nothing else either.
        read.Empty = pages[0][0] == 0 && pages[0].Skip(1).Take(2).Concat(pages[1].Take(7)).Concat(read.Id).Concat(read.Name).All(value => value == 0xFF);
        return read;
    }

    static byte[] ColorBytes(int[] leds)
    {
        return leds.SelectMany(color => new[] { (byte)(color >> 16), (byte)(color >> 8), (byte)color }).ToArray();
    }

    // The effect's id holds the colours' CRC, which tells colours read back whole from ones the mouse doesn't give.
    static byte[] IdOf(byte[] colors)
    {
        var id = Encoding.ASCII.GetBytes("\0\0\0\0" + IdTail);
        G515Profile.Put32(id, 0, G515Profile.Crc32(colors));
        return id;
    }

    static byte[] NameOf(byte[] colors)
    {
        var name = new byte[NameLength];
        Encoding.ASCII.GetBytes(Name).CopyTo(name, 0);
        colors.CopyTo(name, ColorsAt);
        return name;
    }

    static bool Holds(Slot slot, byte[] colors)
    {
        return slot.Used && slot.Name.SequenceEqual(NameOf(colors)) && slot.Id.SequenceEqual(IdOf(colors));
    }

    // The light of a profile that plays an effect G-Lite stored; null for any other.
    public static MouseLight LightOf(Hidpp hidpp, byte[] profile)
    {
        const int at = MouseProtocol.LightRecordsAt;
        if (profile[at] != StoredEffect || profile[at + 1] >= Slots) return null;
        try
        {
            var slot = Read(hidpp, profile[at + 1]);
            var colors = slot.Name.Skip(ColorsAt).Take(3 * Leds).ToArray();
            if (!slot.Own || !Holds(slot, colors)) return null;
            var leds = Enumerable.Range(0, Leds).Select(led => colors[3 * led] << 16 | colors[3 * led + 1] << 8 | colors[3 * led + 2]).ToArray();
            return new MouseLight { Effect = MouseProtocol.EachLed, Color = leds[0], Bright = Math.Max(1, Math.Min(100, (int)profile[at + 8])), Leds = leds };
        }
        catch (HidppError) { return null; }
        catch (RefusedException) { return null; }
    }

    // The slots a profile's four records play.
    static IEnumerable<int> PlayedBy(byte[] profile)
    {
        return Enumerable.Range(0, 4).Select(record => MouseProtocol.LightRecordsAt + MouseProtocol.LightRecordLength * record)
            .Where(at => profile[at] == StoredEffect).Select(at => (int)profile[at + 1]);
    }

    // Puts the colours in a slot and returns it: the one that holds them already, else one of G-Lite's that no profile plays, an empty
    // one, or the one only this profile plays. So an upload that stops halfway leaves the light the profile plays, but in the last case.
    // Another program's effect is never replaced. otherProfiles: the mouse's other profiles, which may play a slot too.
    public static int Keep(Hidpp hidpp, int[] ledIds, int[] leds, byte[] profile, IEnumerable<byte[]> otherProfiles)
    {
        if (ledIds.Length != Leds || leds.Length != Leds) throw new RefusedException("Not saved: the mouse lists other LEDs");
        var colors = ColorBytes(leds);
        var slots = Enumerable.Range(0, Slots).Select(slot => Read(hidpp, slot)).ToArray();
        int target = Array.FindIndex(slots, slot => Holds(slot, colors));
        if (target >= 0) return target;
        var others = otherProfiles.SelectMany(PlayedBy).ToArray();
        var played = others.Concat(PlayedBy(profile)).ToArray();
        target = Array.FindIndex(slots, slot => slot.Own && !played.Contains(Array.IndexOf(slots, slot)));
        if (target < 0) target = Array.FindIndex(slots, slot => slot.Empty && !played.Contains(Array.IndexOf(slots, slot)));
        if (target < 0) target = Array.FindIndex(slots, slot => slot.Own && !others.Contains(Array.IndexOf(slots, slot)));
        if (target < 0) throw new RefusedException("Not saved: the mouse's six effect slots are taken");
        Upload(hidpp, target, Packets(ledIds, colors));
        if (!Holds(Read(hidpp, target), colors))
            throw new RefusedException("Not saved: the colors don't read back");
        return target;
    }

    // The upload's packets: the body's length, the body, the end. The body: name, id, frames 1, 0, start 0, length 1, 32 ms and full
    // brightness, then 0x8081's commands for the LEDs, four each, and the frame's end, filled with FF.
    public static byte[][] Packets(int[] ledIds, byte[] colors)
    {
        var body = Enumerable.Repeat((byte)0xFF, BodyLength).ToArray();
        NameOf(colors).CopyTo(body, 0);
        IdOf(colors).CopyTo(body, NameLength);
        new byte[] { 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x20, 0x64 }.CopyTo(body, 48);
        int at = 59;
        for (int start = 0; start < Leds; start += 4)
        {
            body[at] = 0x1B;
            for (int i = 0; i < 4; i++)
            {
                body[at + 1 + 4 * i] = (byte)ledIds[start + i];
                Array.Copy(colors, 3 * (start + i), body, at + 2 + 4 * i, 3);
            }
            at += 17;
        }
        new byte[] { 0x7B, 0x00, 0x00, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }.CopyTo(body, at);
        var first = new byte[PacketLength];
        first[0] = 0x01;
        G515Profile.Put32(first, 5, BodyLength);
        var last = new byte[PacketLength];
        last[0] = 0x03;
        return new[] { first }.Concat(Enumerable.Range(0, BodyLength / PacketLength).Select(i => body.Skip(PacketLength * i).Take(PacketLength).ToArray()))
            .Concat(new[] { last }).ToArray();
    }

    // Each reply has the packet's number and a status: 1 go on, 2 done. Anything else ends it, and no packet is sent twice: one the
    // mouse took without answering would shift the rest.
    static void Upload(Hidpp hidpp, int slot, byte[][] packets)
    {
        if (slot < 0 || slot >= Slots || !IsSlot(hidpp, slot)) throw new RefusedException("Not saved: that isn't an effect slot");
        byte feature = hidpp.FeatureIndex(0x00D0);
        int number = 0;
        try
        {
            var opening = new byte[PacketLength];
            opening[0] = (byte)(FirstEntity + slot);
            opening[1] = 0x01;
            Encoding.ASCII.GetBytes("RGB_V0000").CopyTo(opening, 2);
            Expect(hidpp.CallThenEvent(feature, 4, opening), 0, 1);
            for (number = 1; number <= packets.Length; number++)
                Expect(hidpp.CallThenEvent(feature, number % 4, packets[number - 1]), number, number == packets.Length ? 2 : 1);
        }
        catch (Exception ex)
        {
            Log.Add(hidpp.DeviceLabel ?? "", "error", "light effect to slot " + (slot + 1) + " stopped at packet " + number + ": " + ex.Message);
            // After a timeout or an unplug the connection is dropped (DeviceSession): what the mouse still sends isn't the next upload's.
            if (!(ex is HidppError || ex is RefusedException)) throw;
            throw new RefusedException("Not saved: the mouse stopped the upload");
        }
        Log.Add(hidpp.DeviceLabel ?? "", "sent", "light effect to slot " + (slot + 1), "ok");
    }

    static void Expect(byte[] reply, int number, int status)
    {
        if ((reply[0] << 24 | reply[1] << 16 | reply[2] << 8 | reply[3]) != number || reply[4] != status)
            throw new RefusedException("answered " + BitConverter.ToString(reply, 0, 5).Replace("-", " "));
    }

    // The records as g502x-onboard-rgb wrote them on a real one: the effect in the first active and power-save records, the second
    // ones empty, flags 03. The power-save one at half the brightness, as G-Lite's other lights.
    public static void Play(byte[] profile, int slot, int brightness)
    {
        brightness = Math.Max(1, Math.Min(100, brightness));
        Array.Clear(profile, MouseProtocol.LightRecordsAt, 4 * MouseProtocol.LightRecordLength);
        foreach (int record in new[] { 0, 2 })
            new byte[] { StoredEffect, (byte)slot, 0x00, 0x00, 0x00, 0x01, 0x00, 0x20, (byte)(record == 0 ? brightness : Math.Max(1, brightness / 2)), 0x00, 0x00 }
                .CopyTo(profile, MouseProtocol.LightRecordsAt + MouseProtocol.LightRecordLength * record);
        profile[MouseProtocol.LightFlagsAt] = 0x03;
        MouseProtocol.WriteChecksum(profile);
    }
}
