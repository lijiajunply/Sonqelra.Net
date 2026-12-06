using System.Globalization;
using System.Numerics;
using System.Xml.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Sonqelra.Core;
using Sonqelra.Tablature;

namespace Sonqelra.Backends;

public static partial class MusicXml
{
    private sealed record Bar(Rational Start, Rational End, TimeSignature Meter, int MeterIndex);

    private static (char Step, int Alter, int Octave) XmlPitch(Pitch pitch, int octaveShift = 0)
    {
        var octave = pitch.Octave + octaveShift;
        var bounded = Math.Clamp(octave, 0, 9);
        return (pitch.Step, pitch.Accidental + 12 * (octave - bounded), bounded);
    }

    private static string PartDigest(XElement part)
    {
        var canonical = new StringBuilder();
        void Add(string value) => canonical.Append(Encoding.UTF8.GetByteCount(value)).Append(':').Append(value);
        XElement? Child(XElement e, string name) => e.Elements().FirstOrDefault(x => x.Name.LocalName == name);
        string Value(XElement e, string name, string fallback = "")
        {
            var value = Child(e, name)?.Value;
            return (string.IsNullOrEmpty(value) ? fallback : value).Trim();
        }
        foreach (var measure in part.Elements().Where(e => e.Name.LocalName == "measure"))
        {
            Add("measure");
            foreach (var item in measure.Elements())
            {
                var kind = item.Name.LocalName;
                if (kind == "attributes" && Child(item, "divisions") is not null)
                { Add("divisions"); Add(Value(item, "divisions")); }
                else if (kind is "backup" or "forward")
                { Add(kind); Add(Value(item, "duration")); }
                else if (kind == "note")
                {
                    Add("note"); Add(Value(item, "duration")); Add(Child(item, "chord") is null ? "" : "chord");
                    Add(Child(item, "rest") is null ? "pitched" : "rest");
                    Add(Value(item, "voice", "1")); Add(Value(item, "staff", "1"));
                }
            }
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString())));
    }

    private static string TablatureMetadata(TablatureSettings settings)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", 1); writer.WriteNumber("frets", settings.Guitar.Frets);
            writer.WriteStartArray("tuning");
            foreach (var pitch in settings.Guitar.Tuning) writer.WriteNumberValue(pitch);
            writer.WriteEndArray();
            writer.WriteNumber("capo", settings.Guitar.Capo); writer.WriteString("display", settings.Display);
            writer.WriteNumber("min_fret", settings.MinFret);
            if (settings.MaxFret is { } max) writer.WriteNumber("max_fret", max); else writer.WriteNull("max_fret");
            if (settings.PreferredFret is { } preferred) writer.WriteNumber("preferred_fret", preferred); else writer.WriteNull("preferred_fret");
            writer.WriteBoolean("prefer_open", settings.PreferOpen); writer.WriteNumber("shift_cost", settings.ShiftCost);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public static void Export(Score score, string path) => Export(score, path, null);

    public static void Export(Score score, string path, IReadOnlyDictionary<int, TabArrangement>? tablature)
    {
        var arrangements = new Dictionary<int, TabArrangement>();
        if (tablature is not null)
            foreach (var (index, arrangement) in tablature)
            {
                if (index < 0 || index >= score.Tracks.Count || score.Tracks[index].Tablature is null)
                    throw new ArgumentException("Invalid tablature track index");
                GuitarArranger.Validate(score, index, arrangement);
                arrangements.Add(index, arrangement);
            }
        for (int i = 0; i < score.Tracks.Count; i++)
            if (score.Tracks[i].Tablature is not null && !arrangements.ContainsKey(i))
            {
                var result = PolyphonicGuitarArranger.Arrange(score, i);
                if (result.Arrangement is null)
                    throw new TabException(result.Status == "budget_exhausted" ? "TAB_BUDGET_EXHAUSTED" : "TAB_NO_SOLUTION",
                        "unable to arrange guitar track", result.Diagnostics.FirstOrDefault()?.Reference,
                        source: result.Diagnostics.FirstOrDefault()?.Source, related: result.Diagnostics.FirstOrDefault()?.Related,
                        noteSource: result.Diagnostics.FirstOrDefault()?.NoteSource);
                arrangements.Add(i, result.Arrangement);
            }
        var events = score.Tracks.Select((t, i) => arrangements.TryGetValue(i, out var a)
            ? a.Events.ToArray() : t.Music.IterEvents().ToArray()).ToArray();
        var end = score.Tracks.Select(t => t.Music.Duration).DefaultIfEmpty(0).Max();
        var metaEnd = new[] { score.TempoMap.Tempo[^1].Start, score.MeterMap.Meter[^1].Start }.Max();
        var meters = score.MeterMap.Meter;
        var bars = new List<Bar>();
        Rational position = 0;
        int meterIndex = 0;
        while (bars.Count == 0 || position < end || position <= metaEnd)
        {
            if (meterIndex + 1 < meters.Count && meters[meterIndex + 1].Start == position) meterIndex++;
            var signature = meters[meterIndex].Signature;
            var stop = position + new Rational(4 * signature.Numerator, signature.Denominator);
            if (meterIndex + 1 < meters.Count && meters[meterIndex + 1].Start < stop)
                throw new ArgumentException("MusicXML meter changes must fall on measure boundaries");
            bars.Add(new(position, stop, signature, meterIndex));
            position = stop;
        }

        var times = new List<Rational> { end };
        times.AddRange(score.TempoMap.Tempo.Select(t => t.Start));
        times.AddRange(meters.Select(t => t.Start));
        foreach (var bar in bars)
        {
            times.Add(bar.Start);
            times.Add(bar.End);
        }

        foreach (var e in events.SelectMany(e => e))
        {
            if (e.Start < 0 || e.Start + e.Duration > end)
                throw new ArgumentException("Event lies outside the score duration");
            times.Add(e.Start);
            times.Add(e.Duration);
        }

        BigInteger divisions = 1;
        foreach (var time in times)
            divisions = BigInteger.Abs(divisions / BigInteger.GreatestCommonDivisor(divisions, time.Denominator) *
                                       time.Denominator);
        XElement E(string name, object? value = null) => value is null ? new(name) : new(name, value);

        string T(Rational n) =>
            (n.Numerator * divisions / n.Denominator).ToString(CultureInfo.InvariantCulture);

        string Bpm(Rational n) => ((double)n).ToString("G15", CultureInfo.InvariantCulture);
        var root = new XElement("score-partwise", new XAttribute("version", "4.0"),
            new XElement("work", E("work-title", score.Title)));
        var identification = new XElement("identification");
        var miscellaneous = new XElement("miscellaneous");
        identification.Add(miscellaneous); root.Add(identification);
        var partList = new XElement("part-list");
        root.Add(partList);
        for (int i = 0; i < score.Tracks.Count; i++)
        {
            var track = score.Tracks[i];
            var id = i + 1;
            var info = new XElement("score-part", new XAttribute("id", $"P{id}"), E("part-name", track.Name),
                new XElement("score-instrument", new XAttribute("id", $"I{id}"),
                    E("instrument-name", track.Instrument)));
            try
            {
                info.Add(new XElement("midi-instrument", new XAttribute("id", $"I{id}"),
                    E("midi-program", track.InstrumentToMidiProgram() + 1)));
            }
            catch (ArgumentException)
            {
            }

            partList.Add(info);
        }

        for (int i = 0; i < events.Length; i++)
        {
            var part = new XElement("part", new XAttribute("id", $"P{i + 1}"));
            root.Add(part);
            arrangements.TryGetValue(i, out var arrangement);
            IReadOnlyList<IReadOnlyList<NoteTechnique>> noteTechniques;
            IReadOnlyList<TabConnection> connections;
            if (arrangement is not null)
            {
                noteTechniques = arrangement.NoteTechniques;
                connections = arrangement.Connections.Select(connection => new TabConnection(connection.Kind,
                    connection.FromRef, connection.ToRef, connection.Line, connection.Source)).ToArray();
            }
            else
            {
                (noteTechniques, connections) = GuitarTechniques.Expand(score.Tracks[i].Music, i);
                if (connections.Count > 0)
                    throw new TabException("TAB_TECHNIQUE", "connections require a tablature track",
                        connections[0].ToRef, source: connections[0].Source);
                connections = [];
            }
            if (noteTechniques.Count > 0 && noteTechniques.Count != events[i].Length)
                throw new TabException("TAB_STALE", "arrangement techniques do not match its events");
            var outgoing = new Dictionary<int, TabConnection>();
            var incoming = new Dictionary<int, TabConnection>();
            foreach (var connection in connections)
            {
                outgoing[connection.FromRef.EventIndex] = connection;
                incoming[connection.ToRef.EventIndex] = connection;
            }
            var declarations = arrangement is null ? GuitarAnnotations.Expand(score.Tracks[i].Music, i) : null;
            var display = arrangement?.Settings.Display;
            var dual = display == "standard_and_tab";
            var writtenShift = arrangement is not null && events[i].All(e => e.Pitch.Octave < 9) ? 1 : 0;
            var voices = new List<List<(int Index, Event Note)>>();
            var ends = new List<Rational>();
            foreach (var (note, eventIndex) in events[i].Select((note, eventIndex) => (note, eventIndex)).OrderBy(x => x.note.Start).ThenBy(x => x.note.Pitch.Midi).ThenBy(x => x.eventIndex))
            {
                int voice = arrangement is null ? -1 : voices.FindIndex(v => v.Count > 0 &&
                    v[^1].Note.Start == note.Start && v[^1].Note.Duration == note.Duration);
                if (voice < 0) voice = ends.FindIndex(last => last <= note.Start);
                if (voice < 0)
                {
                    voice = ends.Count;
                    ends.Add(0);
                    voices.Add([]);
                }

                voices[voice].Add((eventIndex, note));
                ends[voice] = note.Start + note.Duration;
            }

            if (voices.Count == 0) voices.Add([]);
            for (int j = 0; j < bars.Count; j++)
            {
                var bar = bars[j];
                var measure = new XElement("measure", new XAttribute("number", j + 1));
                part.Add(measure);
                if (j == 0 || meters[bar.MeterIndex].Start == bar.Start)
                {
                    var attr = new XElement("attributes");
                    if (j == 0) attr.Add(E("divisions", divisions));
                    attr.Add(new XElement("time", E("beats", bar.Meter.Numerator),
                        E("beat-type", bar.Meter.Denominator)));
                    if (j == 0)
                    {
                        if (dual) attr.Add(E("staves", 2));
                        if (arrangement is null || display != "tab")
                        {
                            var clef = new XElement("clef", E("sign", "G"), E("line", 2));
                            if (dual) clef.SetAttributeValue("number", 1);
                            attr.Add(clef);
                        }
                        if (arrangement is not null && display != "standard")
                        {
                            var clef = new XElement("clef", E("sign", "TAB"), E("line", 5));
                            if (dual) clef.SetAttributeValue("number", 2);
                            attr.Add(clef);
                            var details = new XElement("staff-details");
                            if (dual) { details.Add(new XAttribute("number", 2)); details.Add(E("staff-type", "alternate")); }
                            details.Add(E("staff-lines", 6));
                            foreach (var (midi, stringIndex) in arrangement.Settings.Guitar.Tuning.Select((midi, stringIndex) => (midi, stringIndex)))
                            {
                                var tuning = Pitch.FromMidi(midi);
                                var (step, alter, octave) = XmlPitch(tuning);
                                var line = new XElement("staff-tuning", new XAttribute("line", 6 - stringIndex), E("tuning-step", step));
                                if (alter != 0) line.Add(E("tuning-alter", alter));
                                line.Add(E("tuning-octave", octave));
                                details.Add(line);
                            }
                            if (arrangement.Settings.Guitar.Capo > 0) details.Add(E("capo", arrangement.Settings.Guitar.Capo));
                            attr.Add(details);
                        }
                        if (arrangement is not null && display != "tab")
                        {
                            var transpose = new XElement("transpose", E("chromatic", 0), E("octave-change", -writtenShift));
                            if (dual) transpose.SetAttributeValue("number", 1);
                            attr.Add(transpose);
                        }
                    }
                    measure.Add(attr);
                }

                foreach (var (start, bpm) in score.TempoMap.Tempo.Where(t => bar.Start <= t.Start && t.Start < bar.End))
                {
                    var direction = new XElement("direction",
                        new XElement("direction-type",
                            new XElement("metronome", E("beat-unit", "quarter"), E("per-minute", Bpm(bpm)))));
                    if (start != bar.Start) direction.Add(E("offset", T(start - bar.Start)));
                    direction.Add(new XElement("sound", new XAttribute("tempo", Bpm(bpm))));
                    measure.Add(direction);
                }

                for (int staff = 1; staff <= (dual ? 2 : 1); staff++)
                for (int vi = 0; vi < voices.Count; vi++)
                {
                    if (vi > 0 || staff > 1) measure.Add(new XElement("backup", E("duration", T(bar.End - bar.Start))));
                    var cursor = bar.Start;
                    int xmlVoice = vi + 1 + (dual && staff == 2 ? voices.Count : 0);
                    int? xmlStaff = dual ? staff : null;
                    int writtenOctave = arrangement is not null && (display == "standard" || dual && staff == 1) ? writtenShift : 0;
                    Event? previous = null;
                    foreach (var (eventIndex, note) in voices[vi])
                    {
                        var noteEnd = note.Start + note.Duration;
                        if (note.Start >= bar.End || noteEnd <= bar.Start) continue;
                        var onset = note.Start > bar.Start ? note.Start : bar.Start;
                        var offset = noteEnd < bar.End ? noteEnd : bar.End;
                        if (onset > cursor) WriteNote(measure, null, onset - cursor, divisions, xmlVoice, false, false, staff: xmlStaff);
                        WriteNote(measure, note, offset - onset, divisions, xmlVoice, note.Start < onset,
                            noteEnd > offset, dual && staff == 1 ? null : arrangement?.Positions[eventIndex], previous is not null &&
                            previous.Start == note.Start && previous.Duration == note.Duration, xmlStaff, writtenOctave,
                            dual && staff == 2, declarations?.GetValueOrDefault(new TabEventRef(i, eventIndex)),
                            noteTechniques is { Count: > 0 } && noteTechniques[eventIndex].Count > 0 ? noteTechniques[eventIndex][0] : null,
                            !(note.Start < onset) ? outgoing.GetValueOrDefault(eventIndex) : null,
                            !(note.Start < onset) ? incoming.GetValueOrDefault(eventIndex) : null);
                        cursor = offset;
                        previous = note;
                    }

                    if (cursor < bar.End) WriteNote(measure, null, bar.End - cursor, divisions, xmlVoice, false, false, staff: xmlStaff);
                }
            }
        }

        foreach (var (part, index) in root.Elements("part").Select((part, index) => (part, index)))
        {
            var duration = score.Tracks[index].Music.Duration;
            if (duration != bars[^1].End)
                miscellaneous.Add(new XElement("miscellaneous-field", new XAttribute("name", $"sonqelra:part-duration:P{index + 1}"),
                    $"{duration}|{PartDigest(part)}"));
            if (score.Tracks[index].Tablature is { } settings)
                miscellaneous.Add(new XElement("miscellaneous-field", new XAttribute("name", $"sonqelra:tablature:P{index + 1}"),
                    $"{TablatureMetadata(settings)}|{PartDigest(part)}"));
        }
        if (!miscellaneous.HasElements) identification.Remove();
        new XDocument(new XDeclaration("1.0", "utf-8", null), root).Save(path);
    }

    private static void WriteNote(XElement parent, Event? e, Rational duration, BigInteger divisions, int voice,
        bool tieStop, bool tieStart, TabPosition? position = null, bool chord = false, int? staff = null, int writtenOctave = 0, bool silent = false,
        TabConstraints? declaration = null, NoteTechnique? technique = null, TabConnection? connectionStart = null,
        TabConnection? connectionStop = null)
    {
        var note = new XElement("note");
        parent.Add(note);
        if (silent && e is not null) note.Add(new XElement("cue"));
        if (chord) note.Add(new XElement("chord"));
        if (e is null) note.Add(new XElement("rest"));
        else
        {
            var (step, alter, octave) = XmlPitch(e.Pitch, writtenOctave);
            var pitch = new XElement("pitch", new XElement("step", step));
            if (alter != 0) pitch.Add(new XElement("alter", alter));
            pitch.Add(new XElement("octave", octave));
            note.Add(pitch);
        }

        note.Add(new XElement("duration", duration.Numerator * divisions / duration.Denominator));
        if (tieStop && !silent) note.Add(new XElement("tie", new XAttribute("type", "stop")));
        if (tieStart && !silent) note.Add(new XElement("tie", new XAttribute("type", "start")));
        note.Add(new XElement("voice", voice));
        var types = new (string Name, Rational Duration)[]
        {
            ("maxima", 32), ("long", 16), ("breve", 8), ("whole", 4), ("half", 2), ("quarter", 1),
            ("eighth", new(1, 2)), ("16th", new(1, 4)), ("32nd", new(1, 8)), ("64th", new(1, 16)),
            ("128th", new(1, 32)), ("256th", new(1, 64)), ("512th", new(1, 128)), ("1024th", new(1, 256))
        };
        var multipliers = new Rational[] { 1, new(3, 2), new(7, 4), new(15, 8) };
        string? chosen = null;
        int dots = 0;
        foreach (var (name, basis) in types)
        {
            for (int d = 0; d < multipliers.Length; d++)
                if (duration == basis * multipliers[d])
                {
                    chosen = name;
                    dots = d;
                    break;
                }

            if (chosen != null) break;
        }

        Rational? ratio = null;
        if (chosen is null)
        {
            Rational Distance(Rational basis)
            {
                var difference = duration / basis - 1;
                return difference < 0 ? -difference : difference;
            }
            var closest = types.Aggregate((best, current) => Distance(current.Duration) < Distance(best.Duration) ? current : best);
            chosen = closest.Name;
            ratio = duration / closest.Duration;
        }

        var type = new XElement("type", chosen);
        if (silent && e is not null) type.SetAttributeValue("size", "full");
        note.Add(type);
        for (int d = 0; d < dots; d++) note.Add(new XElement("dot"));
        if (ratio is { } r)
            note.Add(new XElement("time-modification", new XElement("actual-notes", r.Denominator),
                new XElement("normal-notes", r.Numerator)));
        if (staff is not null) note.Add(new XElement("staff", staff));
        var stringNumber = position?.String ?? declaration?.String;
        var fret = position?.Fret ?? declaration?.Fret;
        if (tieStop || tieStart || stringNumber is not null || technique is not null ||
            connectionStart is not null || connectionStop is not null)
        {
            var notation = new XElement("notations");
            if (tieStop) notation.Add(new XElement("tied", new XAttribute("type", "stop")));
            if (tieStart) notation.Add(new XElement("tied", new XAttribute("type", "start")));
            foreach (var (connection, marker) in new[] { (connectionStart, "start"), (connectionStop, "stop") })
                if (connection is not null)
                    notation.Add(new XElement("slur", new XAttribute("type", marker),
                        new XAttribute("number", (staff ?? 1).ToString(CultureInfo.InvariantCulture))));
            foreach (var (connection, marker) in new[] { (connectionStart, "start"), (connectionStop, "stop") })
                if (connection is { Kind: "slide" })
                {
                    var slide = new XElement("slide", new XAttribute("type", marker));
                    if (connection.Line == "dashed") slide.SetAttributeValue("line-type", "dashed");
                    notation.Add(slide);
                }
            if (stringNumber is not null || technique is not null ||
                new[] { connectionStart, connectionStop }.Any(c => c is not null && c.Kind != "slide"))
            {
                var technical = new XElement("technical");
                if (stringNumber is { } number)
                {
                    technical.Add(new XElement("string", number));
                    if (fret is not null) technical.Add(new XElement("fret", fret));
                }
                void Marker(TabConnection? connection, string marker)
                {
                    if (connection is null || connection.Kind == "slide") return;
                    var element = new XElement(connection.Kind switch
                    {
                        "hammer_on" => "hammer-on", "pull_off" => "pull-off",
                        _ => throw new ArgumentException($"Unsupported connection {connection.Kind}")
                    });
                    element.SetAttributeValue("type", marker);
                    if (connection.Kind == "hammer_on" && marker == "start") element.Value = "H";
                    else if (connection.Kind == "pull_off" && marker == "start") element.Value = "P";
                    technical.Add(element);
                }
                Marker(connectionStart, "start");
                Marker(connectionStop, "stop");
                if (technique is { Kind: "bend" })
                {
                    var amount = technique.Target!.Value - e!.Pitch.Midi;
                    if (amount is < 1 or > TechniqueCatalog.MaxBendSemitones)
                        throw new TabException("TAB_TECHNIQUE", "bend amount is outside the supported range",
                            source: technique.Source);
                    var bend = new XElement("bend", new XElement("bend-alter", amount));
                    if (technique.Release) bend.Add(new XElement("release"));
                    technical.Add(bend);
                }
                else if (technique is { Kind: "natural_harmonic" })
                {
                    technical.Add(new XElement("harmonic", new XElement("natural"),
                        new XElement("sounding-pitch")));
                }
                else if (technique is { Kind: "palm_mute" })
                    technical.Add(new XElement("other-technical", "PM"));
                notation.Add(technical);
            }
            note.Add(notation);
        }
    }
}
