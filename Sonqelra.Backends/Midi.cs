using System.Numerics;
using System.Text;
using Sonqelra.Core;
using Sonqelra.Tablature;

namespace Sonqelra.Backends;

public static class Midi
{
    private sealed record Message(long Tick, int Order, byte[] Data);

    private sealed class TechniquePlan(IReadOnlyList<IReadOnlyList<NoteTechnique>> techniques,
        IReadOnlyList<TabConnection> connections, IReadOnlyList<Event> events, bool bendLike)
    {
        public IReadOnlyList<IReadOnlyList<NoteTechnique>> Techniques { get; } = techniques;
        public IReadOnlyList<TabConnection> Connections { get; } = connections;
        public IReadOnlyList<Event> Events { get; } = events;
        public bool BendLike { get; } = bendLike;
        public int[] Assignment { get; set; } = [];
        public int[] Channels { get; set; } = [];
    }

    private static byte[] Be(int value, int length)
    {
        var b = new byte[length];
        for (int i = length - 1; i >= 0; i--)
        {
            b[i] = (byte)value;
            value >>= 8;
        }

        return b;
    }

    private static byte[] Var(long value)
    {
        if (value < 0 || value > 0x0fffffff)
            throw new ArgumentOutOfRangeException(nameof(value), "MIDI delta out of range");
        var list = new List<byte> { (byte)(value & 127) };
        while ((value >>= 7) > 0) list.Add((byte)((value & 127) | 128));
        list.Reverse();
        return list.ToArray();
    }

    private static byte[] Meta(byte type, byte[] data) =>
        [0xff, type, .. Var(data.Length), .. data];

    private static long ToTicks(Rational value, int division = 480)
    {
        var ticks = value * division;
        if (ticks < 0 || ticks.Denominator != BigInteger.One || ticks.Numerator > long.MaxValue)
            throw new ArgumentException(
                $"Time {value} cannot be represented exactly at {division} ticks per quarter note");
        return (long)ticks.Numerator;
    }

    public static void Export(Score score, string path, bool techniquePlayback = false, int bendRange = 2)
    {
        if (bendRange is < 1 or > 24)
            throw new ArgumentException("bend_range must be an integer from 1 to 24");
        var channels = Enumerable.Range(0, 16).Where(c => c != 9).ToArray();
        if (score.Tracks.Count(t => !t.IsPercussion) > 15)
            throw new ArgumentException("MIDI export supports at most 15 melodic tracks");
        if (score.Tracks.Where(t => t.IsPercussion).Select(t => t.InstrumentToMidiProgram()).Distinct().Count() > 1)
            throw new ArgumentException("MIDI percussion tracks sharing channel 10 must use the same program");
        var trackEvents = score.Tracks.Select(track => (IReadOnlyList<Event>)track.Music.IterEvents().ToArray()).ToArray();
        var plans = new TechniquePlan?[score.Tracks.Count];
        var melodicChannels = new Queue<int>(channels);
        if (techniquePlayback)
        {
            var melodicNeeded = 0;
            for (var index = 0; index < score.Tracks.Count; index++)
            {
                var track = score.Tracks[index];
                var (techniques, connections) = GuitarTechniques.Expand(track.Music, index);
                if (techniques.Count != trackEvents[index].Count)
                    throw new TabException("TAB_TECHNIQUE", "technique snapshot does not match the event stream");
                var bendLike = techniques.Any(items => items.Count > 0 && items[0].Kind == "bend") ||
                    connections.Any(connection => connection.Kind == "slide");
                var plan = new TechniquePlan(techniques, connections, trackEvents[index], bendLike);
                if (bendLike)
                {
                    if (track.IsPercussion)
                        throw new TabException("TAB_MIDI_BEND_CONFLICT", "percussion cannot use bend or slide playback");
                    if (track.Controls.Any(control => control is PitchBend))
                        throw new TabException("TAB_MIDI_BEND_CONFLICT",
                            "explicit pitch bend conflicts with technique playback");
                    var ends = new List<Rational>();
                    plan.Assignment = new int[trackEvents[index].Count];
                    foreach (var eventIndex in Enumerable.Range(0, trackEvents[index].Count)
                                 .OrderBy(i => trackEvents[index][i].Start)
                                 .ThenBy(i => trackEvents[index][i].Pitch.Midi).ThenBy(i => i))
                    {
                        var note = trackEvents[index][eventIndex];
                        var slot = ends.FindIndex(end => end <= note.Start);
                        if (slot < 0)
                        {
                            slot = ends.Count;
                            ends.Add(0);
                        }

                        ends[slot] = note.Start + note.Duration;
                        plan.Assignment[eventIndex] = slot;
                    }

                    melodicNeeded += ends.Count;
                }
                else
                {
                    melodicNeeded += 1;
                }

                plans[index] = plan;
            }

            if (melodicNeeded > channels.Length)
                throw new TabException("TAB_MIDI_CHANNELS",
                    $"technique playback needs {melodicNeeded} melodic channels, only {channels.Length} are available");
            for (var index = 0; index < score.Tracks.Count; index++)
            {
                var plan = plans[index]!;
                plan.Channels = score.Tracks[index].IsPercussion
                    ? [9]
                    : Enumerable.Range(0, plan.BendLike ? plan.Assignment.Distinct().Count() : 1)
                        .Select(_ => melodicChannels.Dequeue()).ToArray();
            }

            for (var index = 0; index < score.Tracks.Count; index++)
            {
                var plan = plans[index]!;
                for (var noteIndex = 0; noteIndex < plan.Techniques.Count; noteIndex++)
                    foreach (var technique in plan.Techniques[noteIndex])
                    {
                        if (technique.Kind != "bend") continue;
                        var amount = technique.Target!.Value - plan.Events[noteIndex].Pitch.Midi;
                        if (amount < 1 || amount > bendRange)
                            throw new TabException("TAB_MIDI_BEND_RANGE",
                                $"bend exceeds the {bendRange}-semitone MIDI bend range", source: technique.Source);
                    }

                foreach (var connection in plan.Connections)
                {
                    if (connection.Kind != "slide") continue;
                    var amount = Math.Abs(plan.Events[connection.ToRef.EventIndex].Pitch.Midi -
                                          plan.Events[connection.FromRef.EventIndex].Pitch.Midi);
                    if (amount > bendRange)
                        throw new TabException("TAB_MIDI_BEND_RANGE",
                            $"slide exceeds the {bendRange}-semitone MIDI bend range", connection.ToRef,
                            source: connection.Source);
                }
            }
        }

        int Wheel(Rational amount)
        {
            var value = (int)Math.Round((double)amount / bendRange * 8192, MidpointRounding.ToEven);
            return Math.Clamp(value, -8192, 8191);
        }

        long RampTick(Rational position, long start, long end)
        {
            var value = Math.Round((double)(position * 480), MidpointRounding.ToEven);
            return Math.Min(end, Math.Max(start, (long)value));
        }

        using var stream = new MemoryStream();
        stream.Write("MThd"u8);
        stream.Write(Be(6, 4));
        stream.Write(Be(1, 2));
        stream.Write(Be(score.Tracks.Count, 2));
        stream.Write(Be(480, 2));
        for (var index = 0; index < score.Tracks.Count; index++)
        {
            var track = score.Tracks[index];
            var plan = plans[index];
            int channel;
            int[] trackChannels;
            int[] eventChannels;
            IReadOnlyList<IReadOnlyList<NoteTechnique>> techniques;
            IReadOnlyList<TabConnection> connections;
            if (plan is null)
            {
                channel = track.IsPercussion ? 9 : melodicChannels.Dequeue();
                trackChannels = [channel];
                eventChannels = Enumerable.Repeat(channel, trackEvents[index].Count).ToArray();
                techniques = [];
                connections = [];
            }
            else
            {
                trackChannels = plan.Channels;
                channel = trackChannels[0];
                eventChannels = plan.BendLike
                    ? plan.Assignment.Select(slot => trackChannels[slot]).ToArray()
                    : Enumerable.Repeat(channel, trackEvents[index].Count).ToArray();
                techniques = plan.Techniques;
                connections = plan.Connections;
            }

            var events = new List<Message>();
            void Add(long tick, int order, params byte[] data) => events.Add(new(tick, order, data));
            Add(0, 0, Meta(3, Encoding.UTF8.GetBytes(track.Name)));
            foreach (var item in trackChannels)
                Add(0, 0, (byte)(0xc0 | item), (byte)track.InstrumentToMidiProgram());
            foreach (var control in track.Controls)
            {
                byte[] Data(int item) => control switch
                {
                    ControlChange cc => [(byte)(0xb0 | item), (byte)cc.Control, (byte)cc.Value],
                    PitchBend pb => PitchBendData(item, pb.Pitch),
                    _ => throw new ArgumentException("Unsupported track control")
                };
                foreach (var item in trackChannels) Add(ToTicks(control.Start), 0, Data(item));
            }

            if (plan is { BendLike: true })
                foreach (var item in trackChannels)
                {
                    foreach (var (controller, value) in new[] { (101, 0), (100, 0), (6, bendRange), (38, 0) })
                        Add(0, 0, (byte)(0xb0 | item), (byte)controller, (byte)value);
                    Add(0, 0, PitchBendData(item, 0));
                }

            if (index == 0)
            {
                foreach (var (start, bpm) in score.TempoMap.Tempo)
                {
                    var us = new Rational(60_000_000) / bpm;
                    var tempo = (int)Math.Round((double)us, MidpointRounding.ToEven);
                    if (tempo is < 1 or > 0xffffff) throw new ArgumentException("MIDI tempo out of range");
                    Add(ToTicks(start), 0, Meta(0x51, Be(tempo, 3)));
                }

                foreach (var (start, meter) in score.MeterMap.Meter)
                {
                    var exponent = BitOperations.Log2((uint)meter.Denominator);
                    if (meter.Numerator > 255 || exponent > 255)
                        throw new ArgumentException("MIDI time signature out of range");
                    Add(ToTicks(start), 0, Meta(0x58, [(byte)meter.Numerator, (byte)exponent, 24, 8]));
                }
            }

            var outgoing = new Dictionary<int, TabConnection>();
            var incoming = new Dictionary<int, TabConnection>();
            foreach (var connection in connections)
            {
                outgoing[connection.FromRef.EventIndex] = connection;
                incoming[connection.ToRef.EventIndex] = connection;
            }

            var intervals = new Dictionary<int, List<(long Start, long End)>>();
            for (var eventIndex = 0; eventIndex < trackEvents[index].Count; eventIndex++)
            {
                var note = trackEvents[index][eventIndex];
                if (note.Velocity == 0) throw new ArgumentException("MIDI note-on velocity must be between 1 and 127");
                long start = ToTicks(note.Start), end = ToTicks(note.Start + note.Duration);
                int pitch = note.Pitch.Midi;
                if (!intervals.TryGetValue(pitch, out var spans)) intervals[pitch] = spans = [];
                spans.Add((start, end));
                var item = eventChannels[eventIndex];
                var velocity = note.Velocity;
                var techniquesHere = techniques.Count > 0 ? techniques[eventIndex] : Array.Empty<NoteTechnique>();
                if (techniquesHere.Count > 0 && techniquesHere[0].Kind == "palm_mute")
                    velocity = Math.Max(1, velocity * 3 / 5);
                if (incoming.TryGetValue(eventIndex, out var incomingConnection) &&
                    incomingConnection.Kind is "hammer_on" or "pull_off")
                    velocity = Math.Max(1, velocity * 3 / 4);
                Add(start, 8, (byte)(0x90 | item), (byte)pitch, (byte)velocity);
                if (techniquesHere.Count > 0 && techniquesHere[0].Kind == "bend")
                {
                    var technique = techniquesHere[0];
                    var amount = technique.Target!.Value - pitch;
                    var quarter = RampTick(note.Start + note.Duration / 4, start, end);
                    var attack = RampTick(note.Start + note.Duration / 2, start, end);
                    var quarterWheel = Wheel(amount / 2);
                    var attackWheel = Wheel(amount);
                    Add(start, 0, PitchBendData(item, 0));
                    if (quarter > start)
                        Add(quarter, 0, PitchBendData(item, quarterWheel));
                    if (attack > Math.Max(start, quarter))
                        Add(attack, 0, PitchBendData(item, attackWheel));
                    Add(end, 1, (byte)(0x80 | item), (byte)pitch, 0);
                    Add(end, 2, PitchBendData(item, 0));
                }
                else
                {
                    Add(end, 1, (byte)(0x80 | item), (byte)pitch, 0);
                }

                if (outgoing.TryGetValue(eventIndex, out var outgoingConnection) &&
                    outgoingConnection.Kind == "slide")
                {
                    var amount = trackEvents[index][outgoingConnection.ToRef.EventIndex].Pitch.Midi - pitch;
                    var near = RampTick(note.Start + note.Duration * new Rational(3, 4), start, end);
                    var far = RampTick(note.Start + note.Duration * new Rational(7, 8), start, end);
                    var nearWheel = Wheel(amount / 2);
                    var farWheel = Wheel(amount);
                    if (near > start)
                        Add(near, 0, PitchBendData(item, 0));
                    if (far > Math.Max(start, near))
                        Add(far, 0, PitchBendData(item, nearWheel));
                    Add(end, 0, PitchBendData(item, farWheel));
                    Add(end, 2, PitchBendData(item, 0));
                }
            }

            foreach (var spans in intervals.Values)
            {
                var sorted = spans.OrderBy(x => x.Start).ThenBy(x => x.End).ToArray();
                for (int j = 1; j < sorted.Length; j++)
                    if (sorted[j].Start < sorted[j - 1].End)
                        throw new ArgumentException("Overlapping notes with the same MIDI pitch");
            }

            long endTick = Math.Max(ToTicks(track.Music.Duration), events.Max(e => e.Tick));
            Add(endTick, 9, Meta(0x2f, []));
            using var body = new MemoryStream();
            long previous = 0;
            foreach (var e in events.OrderBy(e => e.Tick).ThenBy(e => e.Order))
            {
                body.Write(Var(e.Tick - previous));
                body.Write(e.Data);
                previous = e.Tick;
            }

            stream.Write("MTrk"u8);
            stream.Write(Be(checked((int)body.Length), 4));
            body.Position = 0;
            body.CopyTo(stream);
        }

        File.WriteAllBytes(path, stream.ToArray());
    }

    private static byte[] PitchBendData(int channel, int pitch)
    {
        int value = pitch + 8192;
        return [(byte)(0xe0 | channel), (byte)(value & 127), (byte)(value >> 7)];
    }

    private sealed record MidiEvent(long Tick, int Track, int Kind, int Channel, int A, int B, string? Text = null);

    private sealed class Reader(byte[] bytes)
    {
        private int _offset;
        public int Offset => _offset;
        public int Remaining => bytes.Length - _offset;

        public int Byte()
        {
            if (_offset >= bytes.Length) throw new InvalidDataException("Unexpected end of MIDI file");
            return bytes[_offset++];
        }

        public int Big(int n)
        {
            int result = 0;
            for (int i = 0; i < n; i++) result = checked(result * 256 + Byte());
            return result;
        }

        public long Variable()
        {
            long value = 0;
            for (int i = 0; i < 4; i++)
            {
                int b = Byte();
                value = (value << 7) | (uint)(b & 127);
                if ((b & 128) == 0) return value;
            }

            throw new InvalidDataException("Invalid MIDI variable length quantity");
        }

        public byte[] Bytes(int n)
        {
            if (n < 0 || n > Remaining) throw new InvalidDataException("Truncated MIDI file");
            var r = bytes.AsSpan(_offset, n).ToArray();
            _offset += n;
            return r;
        }
    }

    public static Score Import(string path)
    {
        var reader = new Reader(File.ReadAllBytes(path));
        if (Encoding.ASCII.GetString(reader.Bytes(4)) != "MThd") throw new InvalidDataException("Invalid MIDI header");
        int size = reader.Big(4);
        if (size < 6) throw new InvalidDataException("Invalid MIDI header");
        int format = reader.Big(2), trackCount = reader.Big(2), division = reader.Big(2);
        reader.Bytes(size - 6);
        if (format == 2) throw new ArgumentException("MIDI type 2 contains independent timelines");
        if (format is not (0 or 1)) throw new ArgumentException("Unsupported MIDI type");
        if ((division & 0x8000) != 0 || division == 0)
            throw new ArgumentException("SMPTE time division is not supported");
        var all = new List<MidiEvent>();
        var trackEnds = new long[trackCount];
        var names = new string[trackCount];
        for (int tr = 0; tr < trackCount; tr++)
        {
            if (Encoding.ASCII.GetString(reader.Bytes(4)) != "MTrk")
                throw new InvalidDataException("Expected MIDI track");
            int length = reader.Big(4);
            var r = new Reader(reader.Bytes(length));
            long tick = 0;
            int running = 0;
            while (r.Remaining > 0)
            {
                tick = checked(tick + r.Variable());
                int status = r.Byte();
                int first = -1;
                if (status < 128)
                {
                    if (running == 0) throw new InvalidDataException("Invalid running status");
                    first = status;
                    status = running;
                }
                else if (status < 0xf0) running = status;
                else running = 0;

                if (status == 0xff)
                {
                    int type = r.Byte();
                    int len = checked((int)r.Variable());
                    var data = r.Bytes(len);
                    if (type == 3) names[tr] = Encoding.UTF8.GetString(data);
                    else if (type == 0x51 && len == 3)
                        all.Add(new(tick, tr, 0x51, 0, (data[0] << 16) | (data[1] << 8) | data[2], 0));
                    else if (type == 0x58 && len >= 2)
                    {
                        if (data[1] > 30) throw new InvalidDataException("Invalid MIDI meter");
                        all.Add(new(tick, tr, 0x58, 0, data[0], 1 << data[1]));
                    }

                    if (type == 0x2f) break;
                    continue;
                }

                if (status is 0xf0 or 0xf7)
                {
                    r.Bytes(checked((int)r.Variable()));
                    continue;
                }

                if (status >= 0xf0) throw new InvalidDataException("Unsupported MIDI message");
                int kind = status & 0xf0, ch = status & 15;
                int a = first >= 0 ? first : r.Byte();
                int b = kind is 0xc0 or 0xd0 ? 0 : r.Byte();
                if (a > 127 || b > 127) throw new InvalidDataException("Invalid MIDI data");
                all.Add(new(tick, tr, kind, ch, a, b));
            }

            trackEnds[tr] = tick;
        }

        var tempos = new SortedDictionary<long, Rational> { { 0, 120 } };
        var meters = new SortedDictionary<long, TimeSignature> { { 0, new(4, 4) } };
        foreach (var e in all.Where(e => e.Kind is 0x51 or 0x58).OrderBy(e => e.Tick).ThenBy(e => e.Track))
        {
            if (e.Kind == 0x51)
            {
                if (e.A == 0) throw new ArgumentException("MIDI tempo must be positive");
                tempos[e.Tick] = new(60_000_000, e.A);
            }
            else meters[e.Tick] = new(e.A, e.B);
        }

        var controls = new Dictionary<int, List<(long Tick, int Track, TrackControl Control)>>();
        var controlParts = new Dictionary<int, (int Track, int Program)>();
        var parts = new List<Dictionary<(int Channel, int Program), List<Music>>>();
        for (int tr = 0; tr < trackCount; tr++)
        {
            var programs = new int[16];
            var active = new Dictionary<(int, int), Queue<(long Start, int Velocity, int Program)>>();
            var part = new Dictionary<(int, int), List<Music>>();
            parts.Add(part);
            foreach (var e in all.Where(e => e.Track == tr && e.Kind < 0xf0))
            {
                if (e.Kind == 0xc0) programs[e.Channel] = e.A;
                else if (e.Kind is 0xb0 or 0xe0)
                {
                    TrackControl c = e.Kind == 0xb0
                        ? new ControlChange(new(e.Tick, division), e.A, e.B)
                        : new PitchBend(new(e.Tick, division), (e.A | (e.B << 7)) - 8192);
                    if (!controls.TryGetValue(e.Channel, out var list)) controls[e.Channel] = list = [];
                    list.Add((e.Tick, tr, c));
                    controlParts.TryAdd(e.Channel, (tr, programs[e.Channel]));
                }
                else if (e is { Kind: 0x90, B: > 0 })
                {
                    var key = (e.Channel, e.A);
                    if (!active.TryGetValue(key, out var q)) active[key] = q = new();
                    q.Enqueue((e.Tick, e.B, programs[e.Channel]));
                }
                else if (e.Kind == 0x80 || e is { Kind: 0x90, B: 0 })
                {
                    var key = (e.Channel, e.A);
                    if (!active.TryGetValue(key, out var q) || q.Count == 0)
                        throw new ArgumentException($"Unmatched note-off in MIDI track {tr}");
                    var (start, velocity, program) = q.Dequeue();
                    if (e.Tick <= start) throw new ArgumentException("Non-positive note duration");
                    if (!part.TryGetValue((e.Channel, program), out var notes)) part[(e.Channel, program)] = notes = [];
                    notes.Add(new Sequence([
                        new Rest(new(start, division)),
                        new Note(Pitch.FromMidi(e.A), new(e.Tick - start, division), velocity)
                    ]));
                }
            }

            if (active.Values.Any(q => q.Count > 0)) throw new ArgumentException($"Unclosed notes in MIDI track {tr}");
        }

        var noteChannels = parts.SelectMany(p => p.Keys).Select(k => k.Channel).ToHashSet();
        foreach (var (channel, part) in controlParts)
            if (!noteChannels.Contains(channel))
                parts[part.Track][(channel, part.Program)] = [];
        var tracks = new List<Track>();
        for (int tr = 0; tr < trackCount; tr++)
            foreach (var (key, notes) in parts[tr])
            {
                string name = string.IsNullOrEmpty(names[tr]) ? $"Track {tr + 1}" : names[tr];
                if (parts[tr].Count > 1) name += $" (channel {key.Channel + 1}, program {key.Program + 1})";
                var music = new Core.Parallel(notes.Append(new Rest(new Rational(trackEnds[tr], division))));
                var cs = controls.TryGetValue(key.Channel, out var list)
                    ? list.OrderBy(c => c.Tick).ThenBy(c => c.Track).Select(c => c.Control)
                    : [];
                tracks.Add(new(music, Instruments.GeneralMidi[key.Program], name, key.Channel == 9, cs));
            }

        if (tracks.Count == 0) tracks.Add(new(new Rest(0), "Piano", "Track 1"));
        return new Score(tracks, Path.GetFileNameWithoutExtension(path),
            new TempoMap(tempos.Select(t => (new Rational(t.Key, division), t.Value))),
            new MeterMap(meters.Select(m => (new Rational(m.Key, division), m.Value))));
    }
}