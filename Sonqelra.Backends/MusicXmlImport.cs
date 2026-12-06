using System.Globalization;
using System.Numerics;
using System.Xml.Linq;
using System.Xml;
using System.Text.Json;
using Sonqelra.Core;
using Sonqelra.Tablature;

namespace Sonqelra.Backends;

public static partial class MusicXml
{
    /// <summary>Read timed notes and metadata from an uncompressed partwise MusicXML file.</summary>
    public static Score Import(string path)
    {
        var root = XDocument.Load(path, LoadOptions.SetLineInfo).Root ?? throw new ArgumentException("Empty MusicXML document");
        if (root.Name.LocalName != "score-partwise") throw new ArgumentException("Only MusicXML score-partwise is supported");
        IEnumerable<XElement> Children(XElement e, string name) => e.Elements().Where(x => x.Name.LocalName == name);
        XElement? Child(XElement e, string name) => Children(e, name).FirstOrDefault();
        string? Text(XElement e, string name) => Child(e, name)?.Value;
        int Int(string? value) => int.Parse(value ?? throw new ArgumentException("Missing MusicXML value"), CultureInfo.InvariantCulture);
        Rational DecimalRational(string value)
        {
            decimal number = decimal.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
            var bits = decimal.GetBits(number);
            var integer = ((BigInteger)(uint)bits[2] << 64) | ((BigInteger)(uint)bits[1] << 32) | (uint)bits[0];
            if ((bits[3] & int.MinValue) != 0) integer = -integer;
            return new Rational(integer, BigInteger.Pow(10, (bits[3] >> 16) & 0x7f));
        }
        var definitions = Children(Child(root, "part-list") ?? throw new ArgumentException("Missing part-list"), "score-part")
            .ToDictionary(x => (string?)x.Attribute("id") ?? throw new ArgumentException("Missing part id"));
        var savedDurations = new Dictionary<string, (Rational Duration, string Digest)>();
        var savedSettings = new Dictionary<string, (TablatureSettings Settings, string Digest)>();
        var identification = Child(root, "identification");
        var miscellaneous = identification is null ? null : Child(identification, "miscellaneous");
        const string durationPrefix = "sonqelra:part-duration:";
        const string settingsPrefix = "sonqelra:tablature:";
        if (miscellaneous is not null)
            foreach (var field in Children(miscellaneous, "miscellaneous-field"))
            {
                var name = (string?)field.Attribute("name") ?? "";
                if (name.StartsWith(settingsPrefix, StringComparison.Ordinal))
                {
                    var configPartId = name[settingsPrefix.Length..];
                    var separator = field.Value.LastIndexOf('|');
                    if (configPartId.Length == 0 || separator < 0 || savedSettings.ContainsKey(configPartId))
                        throw new ArgumentException("Invalid or duplicate Sonqelra tablature metadata");
                    try
                    {
                        using var json = JsonDocument.Parse(field.Value[..separator]);
                        var config = json.RootElement;
                        if (config.GetProperty("version").GetInt32() != 1) throw new ArgumentException("Unsupported tablature metadata version");
                        var guitar = new GuitarConfig(config.GetProperty("frets").GetInt32(),
                            config.GetProperty("tuning").EnumerateArray().Select(x => x.GetInt32()), config.GetProperty("capo").GetInt32());
                        int? OptionalInt(string key) => config.GetProperty(key).ValueKind == JsonValueKind.Null ? null : config.GetProperty(key).GetInt32();
                        var settings = new TablatureSettings(guitar, config.GetProperty("min_fret").GetInt32(),
                            OptionalInt("max_fret"), OptionalInt("preferred_fret"), config.GetProperty("prefer_open").GetBoolean(),
                            config.GetProperty("display").GetString()!, config.GetProperty("shift_cost").GetInt32());
                        savedSettings.Add(configPartId, (settings, field.Value[(separator + 1)..]));
                    }
                    catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException or ArgumentException)
                    { throw new ArgumentException("Invalid Sonqelra tablature metadata", ex); }
                    continue;
                }
                if (!name.StartsWith(durationPrefix, StringComparison.Ordinal)) continue;
                var partId = name[durationPrefix.Length..];
                var values = field.Value.Split('|');
                if (partId.Length == 0 || values.Length != 2 || savedDurations.ContainsKey(partId))
                    throw new ArgumentException("Invalid or duplicate Sonqelra duration metadata");
                try { savedDurations.Add(partId, (Rational.Parse(values[0]), values[1])); }
                catch (Exception ex) when (ex is FormatException or DivideByZeroException)
                { throw new ArgumentException("Invalid Sonqelra duration metadata", ex); }
            }
        var tempos = new SortedDictionary<Rational, Rational> { [0] = 120 };
        var meters = new SortedDictionary<Rational, TimeSignature> { [0] = new(4, 4) };
        var tracks = new List<Track>();
        foreach (var part in Children(root, "part"))
        {
            var id = (string?)part.Attribute("id") ?? throw new ArgumentException("Missing part id");
            if (!definitions.TryGetValue(id, out var info)) throw new ArgumentException("MusicXML part has no score-part definition");
            var midi = Child(info, "midi-instrument");
            int program = midi == null ? 1 : Int(Text(midi, "midi-program") ?? "1");
            int channel = midi == null ? 1 : Int(Text(midi, "midi-channel") ?? "1");
            if (program is < 1 or > 128 || channel is < 1 or > 16) throw new ArgumentException("Invalid MusicXML MIDI program or channel");
            int divisions = 0;
            Rational position = 0;
            var notes = new List<Music>();
            int[]? guitarTuning = null;
            int guitarCapo = 0, maxFret = 0;
            int staves = 1; int? alternateStaff = null;
            var transpositions = new Dictionary<int, int>();
            var pairedNotes = new[] { new Dictionary<(Rational, Rational, int, string), int>(), new Dictionary<(Rational, Rational, int, string), int>() };
            var ties = new Dictionary<(string Voice, Pitch Pitch, int? String),
                (Rational Start, Rational Duration, int? Fret, TabSourceSpan NoteSource, TabSourceSpan? ConstraintSource,
                 IReadOnlyList<TabSourceSpan> RelatedSources)>();
            foreach (var measure in Children(part, "measure"))
            {
                var start = position;
                var cursor = start;
                var end = start;
                Rational? lastStart = null;
                foreach (var item in measure.Elements())
                {
                    switch (item.Name.LocalName)
                    {
                        case "attributes":
                            if (Text(item, "staves") is { } staffCount)
                            {
                                staves = Int(staffCount);
                                if (staves is not (1 or 2)) throw new ArgumentException("Unsupported MusicXML staff association");
                            }
                            foreach (var transpose in Children(item, "transpose"))
                            {
                                int staff = Int((string?)transpose.Attribute("number") ?? "1");
                                if (Int(Text(transpose, "chromatic") ?? "0") != 0 || Child(transpose, "double") is not null)
                                    throw new ArgumentException("Unsupported MusicXML instrument transposition");
                                transpositions[staff] = Int(Text(transpose, "octave-change") ?? "0");
                            }
                            if (Text(item, "divisions") is { } div)
                            {
                                divisions = Int(div);
                                if (divisions <= 0) throw new ArgumentException("MusicXML divisions must be positive");
                            }
                            if (Child(item, "time") is { } time)
                                meters[cursor] = new TimeSignature(Int(Text(time, "beats")), Int(Text(time, "beat-type")));
                            foreach (var details in Children(item, "staff-details"))
                            {
                                if (Text(details, "staff-type") == "alternate")
                                {
                                    var staff = Int((string?)details.Attribute("number") ?? "1");
                                    if (staves != 2 || staff != 2 || alternateStaff is not (null or 2))
                                        throw new ArgumentException("Unsupported MusicXML alternate staff association");
                                    alternateStaff = 2;
                                }
                                var tunings = Children(details, "staff-tuning").ToArray();
                                var capoText = Text(details, "capo");
                                if (tunings.Length == 0 && capoText is null) continue;
                                if (tunings.Length != 6) throw new ArgumentException("MusicXML guitar tuning must specify six strings");
                                var strings = new int?[6];
                                foreach (var tuning in tunings)
                                {
                                    var line = Int((string?)tuning.Attribute("line"));
                                    if (line is < 1 or > 6 || strings[6 - line] is not null) throw new ArgumentException("Invalid MusicXML guitar tuning line");
                                    var alter = DecimalRational(Text(tuning, "tuning-alter") ?? "0");
                                    if (alter.Denominator != BigInteger.One) throw new ArgumentException("Microtonal MusicXML tuning is not supported");
                                    var step = Text(tuning, "tuning-step") ?? "";
                                    if (step.Length != 1) throw new ArgumentException("Invalid MusicXML tuning step");
                                    strings[6 - line] = new Pitch(step[0], (int)alter.Numerator, Int(Text(tuning, "tuning-octave"))).Midi;
                                }
                                var capo = Int(capoText ?? "0");
                                if (capo < 0) throw new ArgumentException("Invalid MusicXML capo");
                                var pitches = strings.Select(p => p!.Value).ToArray();
                                if (guitarTuning is not null && (!guitarTuning.SequenceEqual(pitches) || guitarCapo != capo))
                                    throw new ArgumentException("Changing MusicXML guitar tuning or capo is not supported");
                                guitarTuning = pitches; guitarCapo = capo;
                            }
                            break;
                        case "direction":
                            if (Child(item, "sound")?.Attribute("tempo") is { } bpm)
                            {
                                int offset = Int(Text(item, "offset") ?? "0");
                                if (offset != 0 && divisions == 0) throw new ArgumentException("MusicXML divisions are required");
                                tempos[cursor + (offset == 0 ? 0 : new Rational(offset, divisions))] = DecimalRational(bpm.Value);
                            }
                            break;
                        case "backup":
                        case "forward":
                        case "note":
                            var kind = item.Name.LocalName;
                            if (kind == "note" && Child(item, "grace") != null) throw new ArgumentException("MusicXML grace notes are not supported");
                            if (divisions == 0) throw new ArgumentException("MusicXML divisions are required before durations");
                            var duration = new Rational(BigInteger.Parse(Text(item, "duration") ?? throw new ArgumentException("Missing duration"), CultureInfo.InvariantCulture), divisions);
                            if (duration <= 0) throw new ArgumentException("MusicXML duration must be positive");
                            if (kind == "backup")
                            {
                                cursor -= duration;
                                if (cursor < start) throw new ArgumentException("MusicXML backup precedes measure");
                                break;
                            }
                            if (kind == "forward")
                            {
                                cursor += duration;
                                if (cursor > end) end = cursor;
                                break;
                            }
                            bool chord = Child(item, "chord") != null;
                            if (chord && lastStart == null) throw new ArgumentException("MusicXML chord has no preceding note");
                            var noteStart = chord ? lastStart!.Value : cursor;
                            if (!chord) { lastStart = cursor; cursor += duration; }
                            if (noteStart + duration > end) end = noteStart + duration;
                            if (cursor > end) end = cursor;
                            if (Child(item, "pitch") is { } pitchElement)
                            {
                                var lineInfo = (IXmlLineInfo)item;
                                var noteSource = new TabSourceSpan(path, lineInfo.LineNumber, lineInfo.LinePosition,
                                    lineInfo.LineNumber, lineInfo.LinePosition + 1);
                                var alter = DecimalRational(Text(pitchElement, "alter") ?? "0");
                                if (alter.Denominator != BigInteger.One) throw new ArgumentException("Microtonal MusicXML pitches are not supported");
                                var step = Text(pitchElement, "step") ?? "";
                                if (step.Length != 1) throw new ArgumentException("Invalid pitch step");
                                var staffNumber = Int(Text(item, "staff") ?? "1");
                                if (staves == 1 && staffNumber != 1) throw new ArgumentException("Ambiguous MusicXML staff association");
                                if (staves == 2 && (alternateStaff != 2 || staffNumber is not (1 or 2)))
                                    throw new ArgumentException("Ambiguous MusicXML staff association");
                                var pitch = new Pitch(step[0], (int)alter.Numerator, Int(Text(pitchElement, "octave")) + transpositions.GetValueOrDefault(staffNumber));
                                _ = pitch.Midi;
                                if (staves == 2)
                                {
                                    var tiesForPair = Children(item, "tie").ToArray();
                                    if (tiesForPair.Length == 0 && Child(item, "notations") is { } pairNotations)
                                        tiesForPair = Children(pairNotations, "tied").ToArray();
                                    var tieTypes = string.Join(",", tiesForPair.Select(t => (string?)t.Attribute("type") ?? "").OrderBy(t => t, StringComparer.Ordinal));
                                    var pairKey = (noteStart, duration, pitch.Midi, tieTypes);
                                    var pairs = pairedNotes[staffNumber - 1];
                                    pairs[pairKey] = pairs.GetValueOrDefault(pairKey) + 1;
                                    if (staffNumber == 1) break;
                                }
                                var technical = Child(Child(item, "notations") ?? new XElement("notations"), "technical");
                                var stringText = technical is null ? null : Text(technical, "string");
                                var fretText = technical is null ? null : Text(technical, "fret");
                                if (fretText is not null && stringText is null) throw new ArgumentException("MusicXML fret requires a string");
                                int? stringNumber = stringText is null ? null : Int(stringText);
                                int? fret = fretText is null ? null : Int(fretText);
                                if (fret is not null) maxFret = Math.Max(maxFret, fret.Value);
                                TabSourceSpan? constraintSource = stringNumber is null ? null : noteSource;
                                IReadOnlyList<TabSourceSpan> relatedSources = [];
                                if (stringNumber is < 1 or > 6 || fret is < 0) throw new ArgumentException("Invalid MusicXML guitar string or fret");
                                var key = (Text(item, "voice") ?? "1", pitch, stringNumber);
                                var tieElements = Children(item, "tie").ToArray();
                                if (tieElements.Length == 0 && Child(item, "notations") is { } notations)
                                    tieElements = Children(notations, "tied").ToArray();
                                var types = tieElements.Select(t => (string?)t.Attribute("type")).ToHashSet();
                                if (types.Contains("stop"))
                                {
                                    if (!ties.ContainsKey(key))
                                    {
                                        var matching = ties.Keys.Where(k => k.Voice == key.Item1 && k.Pitch == pitch &&
                                            (stringNumber is null || k.String is null)).ToArray();
                                        if (matching.Length != 1) throw new ArgumentException("Unmatched or ambiguous MusicXML tie stop");
                                        key = matching[0];
                                    }
                                    if (stringNumber is null) stringNumber = key.Item3;
                                    var old = ties[key];
                                    ties.Remove(key);
                                    if (old.Start + old.Duration != noteStart) throw new ArgumentException("Non-contiguous MusicXML tie");
                                    if (old.Fret is not null && fret is not null && old.Fret != fret)
                                        throw new ArgumentException("Conflicting MusicXML tied guitar positions");
                                    fret ??= old.Fret;
                                    if (constraintSource is not null && old.ConstraintSource is not null)
                                        relatedSources = [..old.RelatedSources, old.ConstraintSource];
                                    else
                                    {
                                        relatedSources = old.RelatedSources;
                                        constraintSource ??= old.ConstraintSource;
                                    }
                                    noteSource = old.NoteSource;
                                    noteStart = old.Start;
                                    duration += old.Duration;
                                    key = (Text(item, "voice") ?? "1", pitch, stringNumber);
                                }
                                if (types.Contains("start"))
                                {
                                    if (!ties.TryAdd(key, (noteStart, duration, fret, noteSource, constraintSource, relatedSources)))
                                        throw new ArgumentException("Ambiguous MusicXML tie start");
                                }
                                else
                                {
                                    Music note = new SourcedMusic(new Note(pitch, duration, 80), noteSource);
                                    if (stringNumber is { } number) note = new ConstrainedMusic(note, number, fret, constraintSource,
                                        relatedSources: relatedSources);
                                    notes.Add(new Sequence([new Rest(noteStart), note]));
                                }
                            }
                            else if (Child(item, "rest") == null) throw new ArgumentException("Unsupported MusicXML note without pitch or rest");
                            break;
                    }
                }
                position = end;
            }
            if (ties.Count != 0) throw new ArgumentException("Unclosed MusicXML tie");
            if (staves == 2 && (alternateStaff != 2 || pairedNotes[0].Count != pairedNotes[1].Count ||
                                pairedNotes[0].Any(pair => pairedNotes[1].GetValueOrDefault(pair.Key) != pair.Value)))
                throw new ArgumentException("Ambiguous MusicXML alternate staff association");
            if (savedDurations.TryGetValue(id, out var saved))
            {
                if (saved.Digest != PartDigest(part)) throw new ArgumentException("Stale Sonqelra duration metadata; remove it after editing the part");
                if (saved.Duration < 0 || saved.Duration > position || notes.Any(note => note.Duration > saved.Duration))
                    throw new ArgumentException("Invalid Sonqelra source duration");
                position = saved.Duration;
            }
            notes.Add(new Rest(position));
            TablatureSettings? settings = null;
            if (savedSettings.TryGetValue(id, out var savedSettingsEntry))
            {
                settings = savedSettingsEntry.Settings;
                if (savedSettingsEntry.Digest != PartDigest(part))
                    throw new ArgumentException("Stale Sonqelra tablature metadata; remove it after editing the part");
                if (channel == 10) throw new ArgumentException("Percussion tracks cannot use tablature");
                if (guitarTuning is not null && (!settings.Guitar.Tuning.SequenceEqual(guitarTuning) || settings.Guitar.Capo != guitarCapo))
                    throw new ArgumentException("Conflicting MusicXML guitar tuning and Sonqelra tablature metadata");
                if (maxFret > settings.Guitar.Frets - settings.Guitar.Capo)
                    throw new ArgumentException("MusicXML fret exceeds Sonqelra guitar configuration");
                if ((settings.Display == "standard_and_tab") != (staves == 2))
                    throw new ArgumentException("Conflicting MusicXML staves and Sonqelra tablature metadata");
                var firstMeasure = Children(part, "measure").FirstOrDefault();
                var firstAttributes = firstMeasure is null ? null : Child(firstMeasure, "attributes");
                var clefs = firstAttributes is null ? new Dictionary<string, string?>() :
                    Children(firstAttributes, "clef").ToDictionary(c => (string?)c.Attribute("number") ?? "1", c => Text(c, "sign"));
                var validClefs = settings.Display switch
                {
                    "standard_and_tab" => clefs.Count == 2 && clefs.GetValueOrDefault("1") == "G" && clefs.GetValueOrDefault("2") == "TAB",
                    "standard" => clefs.Count == 1 && clefs.GetValueOrDefault("1") == "G",
                    _ => clefs.Count == 1 && clefs.GetValueOrDefault("1") == "TAB"
                };
                if (!validClefs || settings.Display != "standard" && guitarTuning is null)
                    throw new ArgumentException("Conflicting MusicXML clefs or tuning and Sonqelra tablature metadata");
            }
            else if (guitarTuning is not null)
            {
                if (channel == 10) throw new ArgumentException("Percussion tracks cannot use tablature");
                settings = new TablatureSettings(new GuitarConfig(Math.Max(22, checked(guitarCapo + maxFret)), guitarTuning, guitarCapo),
                    display: staves == 2 ? "standard_and_tab" : "tab");
            }
            tracks.Add(new Track(new Sonqelra.Core.Parallel(notes), Instruments.GeneralMidi[program - 1], Text(info, "part-name") ?? id, channel == 10, tablature: settings));
        }
        if (tracks.Count == 0) throw new ArgumentException("MusicXML score contains no parts");
        var work = Child(root, "work");
        string title = (work == null ? null : Text(work, "work-title")) ?? Text(root, "movement-title") ?? Path.GetFileNameWithoutExtension(path);
        return new Score(tracks, title, new TempoMap(tempos.Select(x => (x.Key, x.Value))), new MeterMap(meters.Select(x => (x.Key, x.Value))));
    }
}
