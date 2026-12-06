using Sonqelra.Core;
using Sonqelra.Lang;
using Sonqelra.Backends;
using System.Xml.Linq;
using System.Text.Json;
using Sonqelra.Tablature;

if (args.Contains("--benchmark-tablature"))
{
    Music chord = Note.Create("E4", 1) | Note.Create("G4", 1) | Note.Create("B4", 1);
    var score = new Score([new Track(chord.Repeat(8), "Acoustic Guitar (steel)", "Guitar", tablature: new TablatureSettings())], "Benchmark");
    var stopwatch = System.Diagnostics.Stopwatch.StartNew();
    var result = PolyphonicGuitarArranger.Arrange(score, maxExpansions: 100000, maxStates: 200);
    stopwatch.Stop();
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
        platform = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
        events = 24, max_expansions = 100000, max_states = 200,
        status = result.Status, optimal = result.Optimal, expansions = result.Expansions,
        candidates = result.Candidates, pruned_states = result.PrunedStates, cost = result.Arrangement?.Cost,
        states_generated = result.StatesGenerated, peak_states = result.PeakStates,
        elapsed_seconds = stopwatch.Elapsed.TotalSeconds,
        peak_rss_bytes = System.Diagnostics.Process.GetCurrentProcess().PeakWorkingSet64 is var rss && rss > 0 ? (long?)rss : null
    }));
    return 0;
}

var tests = new (string Name, Action Test)[]
{
    ("Shared exact track duration roundtrip", () =>
    {
        foreach (var backend in new[] { "python", "csharp" })
        {
            var source = Path.Combine(AppContext.BaseDirectory, "Fixtures", "tablature", $"phase3-duration-{backend}.musicxml");
            var score = MusicXml.Import(source);
            Equal(new Rational(3, 2), score.Tracks[0].Music.Duration);
            Equal(new Rational(5), score.Tracks[1].Music.Duration);
            Equal("standard_and_tab", score.Tracks[0].Tablature!.Display);
            Equal("tab", score.Tracks[1].Tablature!.Display);
            var output = Path.Combine(Path.GetTempPath(), $"duration-{Guid.NewGuid()}.musicxml");
            try
            {
                MusicXml.Export(score, output);
                var again = MusicXml.Import(output);
                Equal(new Rational(3, 2), again.Tracks[0].Music.Duration);
                Equal(new Rational(5), again.Tracks[1].Music.Duration);
                var xml = XDocument.Load(source);
                var rest = xml.Root!.Elements("part").Skip(1).First().Descendants("note").First(n => n.Element("rest") is not null);
                var duration = rest.Element("duration")!;
                duration.Value = (int.Parse(duration.Value) + 1).ToString();
                xml.Save(output);
                Equal(true, Throws<ArgumentException>(() => MusicXml.Import(output)).Message.Contains("Stale Sonqelra duration metadata"));
                xml = XDocument.Load(source);
                var tuning = xml.Descendants("tuning-step").First();
                tuning.Value = tuning.Value == "F" ? "E" : "F";
                xml.Save(output);
                Equal(true, Throws<ArgumentException>(() => MusicXml.Import(output)).Message.Contains("Conflicting MusicXML guitar tuning"));
            }
            finally { File.Delete(output); }
        }
    }),
    ("Shared phase three contract", () =>
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "tablature", "phase3.json");
        using var fixture = JsonDocument.Parse(File.ReadAllText(path));
        Equal(3, fixture.RootElement.GetProperty("contract_version").GetInt32());
        foreach (var item in fixture.RootElement.GetProperty("cases").EnumerateArray())
        {
            var score = Compiler.CompileSource(item.GetProperty("source").GetString()!).Scores[0].Score;
            var settings = score.Tracks[0].Tablature!;
            Equal(string.Join(',', item.GetProperty("tuning").EnumerateArray().Select(x => x.GetInt32())), string.Join(',', settings.Guitar.Tuning));
            Equal(item.GetProperty("capo").GetInt32(), settings.Guitar.Capo);
            Equal(item.GetProperty("display").GetString(), settings.Display);
            Equal(item.GetProperty("shift_cost").GetInt32(), settings.ShiftCost);
            var result = GuitarArranger.Arrange(score);
            var pitches = string.Join(',', item.GetProperty("pitches").EnumerateArray().Select(x => x.GetInt32()));
            var positions = string.Join(',', item.GetProperty("positions").EnumerateArray().Select(x => $"{x[0].GetInt32()}:{x[1].GetInt32()}"));
            Equal(pitches, string.Join(',', result.Events.Select(e => e.Pitch.Midi)));
            Equal(positions, string.Join(',', result.Positions.Select(p => $"{p.String}:{p.Fret}")));
            Equal(item.GetProperty("cost").GetInt64(), result.Cost);
            var xmlPath = Path.Combine(Path.GetTempPath(), $"phase3-{Guid.NewGuid()}.musicxml");
            try
            {
                MusicXml.Export(score, xmlPath);
                var xml = XDocument.Load(xmlPath);
                var xmlPositions = xml.Descendants("note").Select(n => n.Descendants("technical").FirstOrDefault())
                    .Where(t => t is not null).Select(t => $"{t!.Element("string")!.Value}:{t.Element("fret")!.Value}");
                Equal(positions, string.Join(',', xmlPositions));
                var imported = MusicXml.Import(xmlPath);
                Equal(settings, imported.Tracks[0].Tablature);
                Equal(pitches, string.Join(',', imported.Tracks[0].Music.IterEvents().Select(e => e.Pitch.Midi)));
                MusicXml.Export(imported, xmlPath);
                var restored = XDocument.Load(xmlPath).Descendants("note").Select(n => n.Descendants("technical").FirstOrDefault())
                    .Where(t => t is not null).Select(t => $"{t!.Element("string")!.Value}:{t.Element("fret")!.Value}");
                Equal(positions, string.Join(',', restored));
            }
            finally { File.Delete(xmlPath); }
        }
    }),
    ("Shared phase four techniques contract", () =>
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "tablature", "phase4.json");
        using var fixture = JsonDocument.Parse(File.ReadAllText(path));
        Equal(4, fixture.RootElement.GetProperty("contract_version").GetInt32());
        var cases = fixture.RootElement.GetProperty("cases").EnumerateArray().ToArray();
        Equal(24, cases.Length);
        Equal(string.Join(',', new[] { "bend", "hammer_on", "natural_harmonic", "palm_mute", "pull_off", "slide" }),
            string.Join(',', cases.Select(c => c.GetProperty("technique").GetString()).Distinct().OrderBy(x => x)));
        foreach (var variant in new[] { "legal", "repeat", "transpose", "invalid" })
            Equal(6, cases.Count(c => c.GetProperty("variant").GetString() == variant));
        static string Positions(TabArrangement result) =>
            string.Join(',', result.Positions.Select(p => $"{p.String}:{p.Fret}"));
        static string Techniques(TabArrangement result) =>
            string.Join('|', result.NoteTechniques.Select(items => string.Join(';', items.Select(item =>
                item.Kind == "bend" ? $"bend:{item.Target}:{item.Release.ToString().ToLowerInvariant()}" :
                item.Kind == "natural_harmonic" ? $"natural_harmonic:{item.Node}" : item.Kind))));
        static string Connections(TabArrangement result) =>
            string.Join('|', result.Connections.Select(item =>
                $"{item.Kind}:{item.FromRef.EventIndex}->{item.ToRef.EventIndex}:{item.FromPosition.String}:{item.FromPosition.Fret}->{item.ToPosition.String}:{item.ToPosition.Fret}:{item.Line}"));
        static string ExpectedTechniques(JsonElement item) => string.Join('|', item.GetProperty("techniques").EnumerateArray()
            .Select(items => string.Join(';', items.EnumerateArray().Select(technique =>
                technique.GetProperty("kind").GetString() == "bend"
                    ? $"bend:{technique.GetProperty("target").GetInt32()}:{technique.GetProperty("release").GetBoolean().ToString().ToLowerInvariant()}"
                    : technique.GetProperty("kind").GetString() == "natural_harmonic"
                        ? $"natural_harmonic:{technique.GetProperty("node").GetInt32()}"
                        : technique.GetProperty("kind").GetString()))));
        static string ExpectedConnections(JsonElement item) => string.Join('|', item.GetProperty("connections").EnumerateArray()
            .Select(connection => $"{connection.GetProperty("kind").GetString()}:{connection.GetProperty("from").GetInt32()}->{connection.GetProperty("to").GetInt32()}:" +
                $"{connection.GetProperty("from_string").GetInt32()}:{connection.GetProperty("from_fret").GetInt32()}->" +
                $"{connection.GetProperty("to_string").GetInt32()}:{connection.GetProperty("to_fret").GetInt32()}:{connection.GetProperty("line").GetString()}"));
        foreach (var item in cases)
        {
            var score = Compiler.CompileSource(item.GetProperty("source").GetString()!).Scores[0].Score;
            if (item.GetProperty("status").GetString() == "error")
            {
                var error = Throws<TabException>(() => PolyphonicGuitarArranger.Arrange(score, 0));
                Equal(item.GetProperty("error_code").GetString(), error.Code);
                Equal(item.GetProperty("error_event").GetInt32(), error.Reference!.Value.EventIndex);
                Equal(true, error.Diagnostic.Source is not null);
                continue;
            }
            var search = PolyphonicGuitarArranger.Arrange(score, 0);
            Equal("success", search.Status);
            Equal(true, search.Optimal);
            var arrangement = search.Arrangement!;
            Equal(string.Join(',', item.GetProperty("midis").EnumerateArray().Select(x => x.GetInt32())),
                string.Join(',', arrangement.Events.Select(e => e.Pitch.Midi)));
            Equal(string.Join(',', item.GetProperty("positions").EnumerateArray().Select(x => $"{x[0].GetInt32()}:{x[1].GetInt32()}")),
                Positions(arrangement));
            Equal(item.GetProperty("cost").GetInt64(), arrangement.Cost);
            Equal(ExpectedTechniques(item), Techniques(arrangement));
            Equal(ExpectedConnections(item), Connections(arrangement));

            var xmlPath = Path.Combine(Path.GetTempPath(), $"phase4-{Guid.NewGuid()}.musicxml");
            try
            {
                MusicXml.Export(score, xmlPath);
                var text = File.ReadAllText(xmlPath);
                var technique = item.GetProperty("technique").GetString();
                if (technique == "hammer_on") Equal(true, text.Contains("<hammer-on"));
                if (technique == "pull_off") Equal(true, text.Contains("<pull-off"));
                if (technique == "slide")
                    Equal(true, text.Contains("<slide type=\"start\"") && text.Contains("<slide type=\"stop\""));
                if (technique == "bend") Equal(true, text.Contains("<bend") && text.Contains("<bend-alter>"));
                if (technique == "natural_harmonic") Equal(true, text.Contains("<harmonic>") && text.Contains("<sounding-pitch"));
                if (technique == "palm_mute") Equal(true, text.Contains("<other-technical>PM</other-technical>"));
                var imported = MusicXml.Import(xmlPath);
                var roundtrip = PolyphonicGuitarArranger.Arrange(imported, 0).Arrangement!;
                Equal(Positions(arrangement), Positions(roundtrip));
                Equal(Techniques(arrangement), Techniques(roundtrip));
                Equal(Connections(arrangement), Connections(roundtrip));
            }
            finally { File.Delete(xmlPath); }
        }
    }),
    ("Phase four artificial harmonic is unsupported", () =>
    {
        var error = Throws<TabException>(() => { _ = new NoteTechnique("artificial_harmonic"); });
        Equal("TAB_TECHNIQUE", error.Code);
        var path = Path.Combine(Path.GetTempPath(), $"phase4-unsupported-{Guid.NewGuid()}.musicxml");
        File.WriteAllText(path, "<score-partwise version=\"4.0\"><part-list><score-part id=\"P1\"><part-name>G</part-name>" +
            "</score-part></part-list><part id=\"P1\"><measure number=\"1\"><attributes><divisions>1</divisions>" +
            "<time><beats>4</beats><beat-type>4</beat-type></time><clef><sign>TAB</sign></clef></attributes>" +
            "<note><pitch><step>E</step><octave>4</octave></pitch><duration>1</duration><voice>1</voice><type>quarter</type>" +
            "<notations><technical><string>1</string><fret>0</fret><harmonic><artificial/></harmonic></technical></notations>" +
            "</note></measure></part></score-partwise>");
        try
        {
            var imported = Throws<TabException>(() => MusicXml.Import(path));
            Equal("TAB_TECHNIQUE", imported.Code);
            Equal(true, imported.Message.Contains("artificial harmonic"));
        }
        finally { File.Delete(path); }
        var unpairedPath = Path.Combine(Path.GetTempPath(), $"phase4-unpaired-{Guid.NewGuid()}.musicxml");
        File.WriteAllText(unpairedPath, "<score-partwise version=\"4.0\"><part-list><score-part id=\"P1\"><part-name>G</part-name>" +
            "</score-part></part-list><part id=\"P1\"><measure number=\"1\"><attributes><divisions>1</divisions>" +
            "<time><beats>4</beats><beat-type>4</beat-type></time><clef><sign>TAB</sign></clef></attributes>" +
            "<note><pitch><step>E</step><octave>4</octave></pitch><duration>1</duration><voice>1</voice><type>quarter</type>" +
            "<notations><technical><string>1</string><fret>0</fret><hammer-on type=\"start\" number=\"1\"/></technical></notations>" +
            "</note></measure></part></score-partwise>");
        try
        {
            var imported = Throws<TabException>(() => MusicXml.Import(unpairedPath));
            Equal("TAB_TECHNIQUE", imported.Code);
            Equal(true, imported.Message.Contains("Unclosed MusicXML technique connection"));
            Equal(true, imported.Diagnostic.Source is not null);
        }
        finally { File.Delete(unpairedPath); }
    }),
    ("Shared guitar tablature fixtures", () =>
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "tablature", "phase1.json");
        using var fixture = JsonDocument.Parse(File.ReadAllText(path));
        Equal(2, fixture.RootElement.GetProperty("contract_version").GetInt32());
        foreach (var item in fixture.RootElement.GetProperty("cases").EnumerateArray())
        {
            var score = Compiler.CompileSource(item.GetProperty("source").GetString()!, "fixture.sonqelra").Scores[0].Score;
            Equal(item.GetProperty("frets").GetInt32(), score.Tracks[0].Tablature!.Guitar.Frets);
            var events = score.Tracks[0].Music.IterEvents().ToArray();
            var expectedEvents = item.GetProperty("events").EnumerateArray().ToArray();
            Equal(expectedEvents.Length, events.Length);
            for (var i = 0; i < events.Length; i++)
            {
                var start = expectedEvents[i].GetProperty("start");
                var duration = expectedEvents[i].GetProperty("duration");
                Equal(new Rational(start[0].GetInt64(), start[1].GetInt64()), events[i].Start);
                Equal(new Rational(duration[0].GetInt64(), duration[1].GetInt64()), events[i].Duration);
                Equal(expectedEvents[i].GetProperty("midi").GetInt32(), events[i].Pitch.Midi);
                Equal(expectedEvents[i].GetProperty("velocity").GetInt32(), events[i].Velocity);
            }
            var constraints = new Dictionary<TabEventRef, TabConstraints>();
            if (item.TryGetProperty("constraints", out var supplied))
                foreach (var c in supplied.EnumerateArray())
                    constraints.Add(new TabEventRef(0, c.GetProperty("event").GetInt32()),
                        new TabConstraints(c.TryGetProperty("string", out var str) ? str.GetInt32() : null,
                                           c.TryGetProperty("fret", out var fret) ? fret.GetInt32() : null));
            if (item.GetProperty("status").GetString() == "error")
            {
                var error = Throws<TabException>(() => GuitarArranger.Arrange(score, constraints: constraints));
                Equal(item.GetProperty("code").GetString(), error.Code);
                Equal(item.GetProperty("event_index").GetInt32(), error.Reference!.Value.EventIndex);
            }
            else
            {
                var result = GuitarArranger.Arrange(score, constraints: constraints);
                Equal(item.GetProperty("cost").GetInt64(), result.Cost);
                var expectedPositions = item.GetProperty("positions").EnumerateArray().ToArray();
                Equal(expectedPositions.Length, result.Positions.Count);
                for (var i = 0; i < expectedPositions.Length; i++)
                    Equal(new TabPosition(expectedPositions[i][0].GetInt32(), expectedPositions[i][1].GetInt32()), result.Positions[i]);
                var xmlPath = Path.Combine(Path.GetTempPath(), $"tab-fixture-{Guid.NewGuid()}.musicxml");
                try
                {
                    MusicXml.Export(score, xmlPath, new Dictionary<int, TabArrangement> { [0] = result });
                    var xml = XDocument.Load(xmlPath);
                    var divisions = int.Parse(xml.Descendants("divisions").First().Value);
                    var notes = xml.Descendants("part").Single().Elements("measure")
                        .SelectMany(measure => measure.Elements("note").Select(note => (Measure: int.Parse(measure.Attribute("number")!.Value), Note: note))).ToArray();
                    var expectedNotes = item.GetProperty("xml_notes").EnumerateArray().ToArray();
                    Equal(expectedNotes.Length, notes.Length);
                    for (var i = 0; i < notes.Length; i++)
                    {
                        var (measure, note) = notes[i]; var expected = expectedNotes[i];
                        Equal(expected.GetProperty("measure").GetInt32(), measure);
                        var duration = expected.GetProperty("duration");
                        Equal(new Rational(duration[0].GetInt64(), duration[1].GetInt64()), new Rational(int.Parse(note.Element("duration")!.Value), divisions));
                        Equal(expected.GetProperty("voice").GetInt32(), int.Parse(note.Element("voice")!.Value));
                        Equal(expected.GetProperty("type").GetString(), note.Element("type")!.Value);
                        Equal(string.Join(",", expected.GetProperty("ties").EnumerateArray().Select(x => x.GetString())),
                            string.Join(",", note.Elements("tie").Select(x => x.Attribute("type")!.Value)));
                        var pitch = note.Element("pitch"); var expPitch = expected.GetProperty("pitch");
                        if (expPitch.ValueKind == JsonValueKind.Null) Equal(true, pitch is null);
                        else
                        {
                            Equal(expPitch[0].GetString(), pitch!.Element("step")!.Value);
                            Equal(expPitch[1].GetInt32(), int.Parse(pitch.Element("alter")?.Value ?? "0"));
                            Equal(expPitch[2].GetInt32(), int.Parse(pitch.Element("octave")!.Value));
                            Equal(expected.GetProperty("string").GetInt32(), int.Parse(note.Descendants("string").Single().Value));
                            Equal(expected.GetProperty("fret").GetInt32(), int.Parse(note.Descendants("fret").Single().Value));
                        }
                    }
                }
                finally { File.Delete(xmlPath); }
            }
        }
    }),
    ("Shared guitar declaration diagnostics", () =>
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "tablature", "diagnostics.json");
        using var fixture = JsonDocument.Parse(File.ReadAllText(path));
        foreach (var item in fixture.RootElement.GetProperty("cases").EnumerateArray())
        {
            var error = Throws<SemanticException>(() => Compiler.CompileSource(item.GetProperty("source").GetString()!, "fixture.sonqelra"));
            Equal("fixture.sonqelra", error.Span.Filename);
            Equal(item.GetProperty("line").GetInt32(), error.Span.Start.Line);
            Equal(item.GetProperty("column").GetInt32(), error.Span.Start.Column);
            var message = item.GetProperty("message").GetString()!;
            Equal(true, item.TryGetProperty("message_contains", out var contains) && contains.GetBoolean()
                ? error.Message.Contains(message, StringComparison.Ordinal)
                : error.Message.EndsWith(message, StringComparison.Ordinal));
        }
    }),
    ("Guitar constraints and MusicXML", () =>
    {
        var settings = new TablatureSettings(GuitarConfig.Standard(12));
        var guitar = GuitarConfig.Standard(12);
        foreach (var (midi, stringIndex) in guitar.Tuning.Select((m, i) => (m, i)))
            Equal(true, GuitarArranger.Candidates(midi, guitar).Contains(new TabPosition(stringIndex + 1, 0)));
        Equal(true, GuitarArranger.Candidates(76, guitar).Contains(new TabPosition(1, 12)));
        Equal(0, GuitarArranger.Candidates(77, guitar).Count);
        var track = new Track(new Rest(3) + Note.Create("E4", 3), "Acoustic Guitar (steel)", "Guitar", tablature: settings);
        var score = new Score([track], "Guitar");
        var locks = new Dictionary<TabEventRef, TabConstraints> { [new(0, 0)] = new(2, 5) };
        var result = GuitarArranger.Arrange(score, constraints: locks);
        Equal(new TabPosition(2, 5), result.Positions[0]);
        locks[new(0, 0)] = new(1, 5);
        Equal("TAB_CONSTRAINT", Throws<TabException>(() => GuitarArranger.Arrange(score, constraints: locks)).Code);
        var path = Path.Combine(Path.GetTempPath(), $"tab-{Guid.NewGuid()}.musicxml");
        try
        {
            MusicXml.Export(score, path, new Dictionary<int, TabArrangement> { [0] = result });
            var xml = XDocument.Load(path);
            Equal("TAB", xml.Descendants("clef").Single().Element("sign")!.Value);
            var tunings = xml.Descendants("staff-tuning").ToArray();
            Equal("6,5,4,3,2,1", string.Join(',', tunings.Select(x => x.Attribute("line")!.Value)));
            var notes = xml.Descendants("note").Where(n => n.Element("pitch") != null).ToArray();
            Equal(2, notes.Length);
            Equal("2,2", string.Join(',', notes.Select(n => n.Descendants("string").Single().Value)));
            Equal("5,5", string.Join(',', notes.Select(n => n.Descendants("fret").Single().Value)));
            Equal("start", notes[0].Descendants("tied").Single().Attribute("type")!.Value);
            Equal("stop", notes[1].Descendants("tied").Single().Attribute("type")!.Value);
            var changed = new Score([new Track(Note.Create("F4", 1), "Acoustic Guitar (steel)", "Guitar", tablature: settings)], "Guitar");
            Equal("TAB_STALE", Throws<TabException>(() => MusicXml.Export(changed, path, new Dictionary<int, TabArrangement> { [0] = result })).Code);
        }
        finally { File.Delete(path); }
    }),
    ("Guitar custom tuning and capo", () =>
    {
        var tuning = new[] { 40, 64, 55, 50, 45, 38 };
        var guitar = new GuitarConfig(12, tuning, 2);
        tuning[0] = 1;
        Equal(40, guitar.Tuning[0]);
        Equal(true, GuitarArranger.Candidates(42, guitar).Contains(new TabPosition(1, 0)));
        Equal(true, GuitarArranger.Candidates(76, guitar).Contains(new TabPosition(2, 10)));
        Equal(false, GuitarArranger.Candidates(77, guitar).Contains(new TabPosition(2, 11)));
        Equal(true, GuitarArranger.Candidates(40, GuitarConfig.DropD(capo: 2)).Contains(new TabPosition(6, 0)));
        Equal(true, guitar == new GuitarConfig(12, new[] { 40, 64, 55, 50, 45, 38 }, 2));
        Throws<ArgumentException>(() => new GuitarConfig(12, new[] { 40, 45 }, 2));
        Throws<ArgumentOutOfRangeException>(() => new GuitarConfig(12, capo: 13));
        Throws<ArgumentOutOfRangeException>(() => new TablatureSettings(guitar, maxFret: 11));
        var originalTrack = new Track(Note.Create("E4", 1), "Acoustic Guitar (steel)", "Guitar", tablature: new TablatureSettings());
        var originalScore = new Score([originalTrack], "Original");
        var cached = GuitarArranger.Arrange(originalScore);
        foreach (var changedGuitar in new[] { GuitarConfig.DropD(), GuitarConfig.Standard(capo: 2) })
        {
            var changed = new Score([new Track(Note.Create("E4", 1), "Acoustic Guitar (steel)", "Guitar", tablature: new TablatureSettings(changedGuitar))], "Original");
            Equal("TAB_STALE", Throws<TabException>(() => GuitarArranger.Validate(changed, 0, cached)).Code);
        }
        var source = "score \"x\" {\n track guitar {\n instrument \"Acoustic Guitar (steel)\"\n tablature {\n tuning [E2, E4, G3, D3, A2, D2]\n capo 2\n }\n play note(E2, 1)\n }\n}";
        var compiled = Compiler.CompileSource(source);
        Equal("40,64,55,50,45,38", string.Join(',', compiled.Scores[0].Score.Tracks[0].Tablature!.Guitar.Tuning));
        Throws<SemanticException>(() => Compiler.CompileSource(source.Replace("E2, E4, G3, D3, A2, D2", "E2, E4")));
        Throws<SemanticException>(() => Compiler.CompileSource(source.Replace("E2, E4", "C10, E4")));
        var path = Path.Combine(Path.GetTempPath(), $"crossed-{Guid.NewGuid()}.musicxml");
        try
        {
            var configured = new GuitarConfig(22, new[] { 40, 64, 55, 50, 45, 38 }, 2);
            var music = new ConstrainedMusic(Note.Create("E2", 1), 6, 0);
            var score = new Score([new Track(music, "Acoustic Guitar (steel)", "Guitar", tablature: new TablatureSettings(configured))], "Crossed");
            MusicXml.Export(score, path);
            var imported = MusicXml.Import(path);
            Equal(configured, imported.Tracks[0].Tablature!.Guitar);
            Equal(new TabPosition(6, 0), GuitarArranger.Arrange(imported).Positions.Single());
            MusicXml.Export(imported, path);
            var xml = XDocument.Load(path);
            Equal("2", xml.Descendants("capo").Single().Value);
            Equal("6", xml.Descendants("string").Single().Value);
            Equal("0", xml.Descendants("fret").Single().Value);
        }
        finally { File.Delete(path); }
    }),
    ("Optional engraving adapter", () =>
    {
        var directory = Path.Combine(Path.GetTempPath(), "sonqelra engraving " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var input = Path.Combine(directory, "source score.xml");
            var output = Path.Combine(directory, "result score.pdf");
            File.WriteAllText(input, "<score-partwise/>");
            File.WriteAllText(output, "old");
            Equal("RENDER_TOOL_MISSING", Throws<EngravingException>(() => Engraving.RenderMusicXml(input, output, Path.Combine(directory, "absent"))).Code);
            if (!OperatingSystem.IsWindows())
            {
                var tool = Path.Combine(directory, "fake tool");
                File.WriteAllText(tool, "#!/bin/sh\nprintf result > \"$2\"\n");
                File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                var result = Engraving.RenderMusicXml(input, output, tool);
                Equal(output, result.Outputs.Single());
                Equal("result", File.ReadAllText(output));
                var capoXml = "<score-partwise><part><measure><attributes><staff-details><staff-tuning line=\"1\"><tuning-step>D</tuning-step><tuning-octave>2</tuning-octave></staff-tuning><capo>2</capo></staff-details></attributes></measure></part></score-partwise>";
                File.WriteAllText(input, capoXml);
                File.WriteAllText(tool, "#!/bin/sh\ncp \"$3\" \"$2\"\n");
                Engraving.RenderMusicXml(input, output, tool);
                Equal("E", XDocument.Load(output).Descendants("tuning-step").Single().Value);
                Equal("2", XDocument.Load(output).Descendants("capo").Single().Value);
                Equal(capoXml, File.ReadAllText(input));
                File.WriteAllText(tool, "#!/bin/sh\necho failure >&2\nexit 3\n");
                var error = Throws<EngravingException>(() => Engraving.RenderMusicXml(input, output, tool));
                Equal("RENDER_FAILED", error.Code);
                Equal(true, error.Stderr.Contains("failure"));
                File.WriteAllText(tool, "#!/bin/sh\nexit 0\n");
                Equal("RENDER_OUTPUT_MISSING", Throws<EngravingException>(() => Engraving.RenderMusicXml(input, output, tool)).Code);
                Equal("E", XDocument.Load(output).Descendants("tuning-step").Single().Value);
                File.WriteAllText(tool, "#!/bin/sh\nprefix=${2%.svg}\nfor n in 10 2 1 part; do printf %s \"$n\" > \"$prefix-$n.svg\"; done\n");
                var pages = Engraving.RenderMusicXml(input, Path.Combine(directory, "result score.svg"), tool).Outputs;
                Equal("result score-1.svg,result score-2.svg,result score-10.svg", string.Join(',', pages.Select(Path.GetFileName)));
                File.WriteAllText(tool, "#!/bin/sh\necho starting >&2\nsleep 10\n");
                var timeout = Throws<EngravingException>(() => Engraving.RenderMusicXml(input, output, tool, timeoutSeconds: 1));
                Equal("RENDER_TIMEOUT", timeout.Code);
                Equal(true, timeout.Stderr.Contains("starting"));
            }
        }
        finally { Directory.Delete(directory, true); }
    }),
    ("Dual guitar staff roundtrip", () =>
    {
        var path = Path.Combine(Path.GetTempPath(), $"dual-{Guid.NewGuid()}.musicxml");
        try
        {
            var settings = new TablatureSettings(display: "standard_and_tab");
            var music = new ConstrainedMusic(Note.Create("E4", 5), 1, 0);
            var score = new Score([new Track(music, "Acoustic Guitar (steel)", "Guitar", tablature: settings)], "Dual");
            MusicXml.Export(score, path);
            var xml = XDocument.Load(path);
            Equal("alternate", xml.Descendants("staff-type").Single().Value);
            Equal("-1", xml.Descendants("octave-change").Single().Value);
            var pitched = xml.Descendants("note").Where(n => n.Element("pitch") is not null).ToArray();
            Equal("1:5,2:4,1:5,2:4", string.Join(',', pitched.Select(n => $"{n.Element("staff")!.Value}:{n.Element("pitch")!.Element("octave")!.Value}")));
            var imported = MusicXml.Import(path);
            Equal("standard_and_tab", imported.Tracks[0].Tablature!.Display);
            Equal(64, imported.Tracks[0].Music.IterEvents().Single().Pitch.Midi);
            Equal(new TabPosition(1, 0), GuitarArranger.Arrange(imported).Positions.Single());
            pitched[0].Element("pitch")!.Element("step")!.Value = "F";
            xml.Save(path);
            Throws<ArgumentException>(() => MusicXml.Import(path));
        }
        finally { File.Delete(path); }
    }),
    ("Dual guitar staff sustained polyphony", () =>
    {
        var path = Path.Combine(Path.GetTempPath(), $"poly-dual-{Guid.NewGuid()}.musicxml");
        try
        {
            var music = Note.Create("E2", 5) | (Note.Create("E4", 1) + Note.Create("G4", 1));
            var score = new Score([new Track(music, "Acoustic Guitar (steel)", "Guitar", tablature: new TablatureSettings(display: "standard_and_tab"))], "Poly");
            var arrangement = GuitarArranger.Arrange(score);
            MusicXml.Export(score, path);
            var voices = XDocument.Load(path).Descendants("note").Where(n => n.Element("pitch") is not null)
                .Select(n => n.Element("voice")!.Value).Distinct().Order().ToArray();
            Equal("1,2,3,4", string.Join(',', voices));
            var imported = MusicXml.Import(path);
            Equal(score.Tracks[0].Music.Duration, imported.Tracks[0].Music.Duration);
            string Events(Score s) => string.Join(';', s.Tracks[0].Music.IterEvents().OrderBy(e => e.Start).ThenBy(e => e.Pitch.Midi)
                .Select(e => $"{e.Start}:{e.Duration}:{e.Pitch.Midi}"));
            Equal(Events(score), Events(imported));
            string Positioned(TabArrangement a) => string.Join(';', a.Events.Zip(a.Positions)
                .OrderBy(x => x.First.Start).ThenBy(x => x.First.Pitch.Midi)
                .Select(x => $"{x.First.Start}:{x.First.Duration}:{x.First.Pitch.Midi}:{x.Second.String}:{x.Second.Fret}"));
            Equal(Positioned(arrangement), Positioned(GuitarArranger.Arrange(imported)));
        }
        finally { File.Delete(path); }
    }),
    ("Guitar shift cost preference", () =>
    {
        var music = Note.Create("A2", 1) + Note.Create("C3", 1);
        TabArrangement Solve(int weight) => GuitarArranger.Arrange(new Score([
            new Track(music, "Acoustic Guitar (steel)", "Guitar", tablature: new TablatureSettings(shiftCost: weight))], "Shift"));
        Equal("5:0,5:3", string.Join(',', Solve(0).Positions.Select(p => $"{p.String}:{p.Fret}")));
        Equal("6:5,5:3", string.Join(',', Solve(10).Positions.Select(p => $"{p.String}:{p.Fret}")));
        Throws<ArgumentOutOfRangeException>(() => new TablatureSettings(shiftCost: -1));
        var source = "score \"G\" {\n track guitar {\n instrument \"Acoustic Guitar (steel)\"\n tablature { shift_cost 10 }\n play note(A2, 1) + note(C3, 1)\n }\n}";
        var compiled = Compiler.CompileSource(source).Scores[0].Score;
        Equal(10, compiled.Tracks[0].Tablature!.ShiftCost);
        Equal("6:5,5:3", string.Join(',', GuitarArranger.Arrange(compiled).Positions.Select(p => $"{p.String}:{p.Fret}")));
        Throws<SemanticException>(() => Compiler.CompileSource(source.Replace("shift_cost 10", "shift_cost -1")));
    }),
    ("Guitar triplet notation", () =>
    {
        var path = Path.Combine(Path.GetTempPath(), $"triplet-{Guid.NewGuid()}.musicxml");
        try
        {
            var music = Note.Create("E4", new Rational(1, 3));
            var score = new Score([new Track(music, "Acoustic Guitar (steel)", "Guitar", tablature: new TablatureSettings())], "Triplet");
            MusicXml.Export(score, path);
            var note = XDocument.Load(path).Descendants("note").First(n => n.Element("pitch") is not null);
            Equal("eighth", note.Element("type")!.Value);
            Equal("3", note.Descendants("actual-notes").Single().Value);
            Equal("2", note.Descendants("normal-notes").Single().Value);
        }
        finally { File.Delete(path); }
    }),
    ("Explicit refingering of imported music", () =>
    {
        var directory = Path.Combine(Path.GetTempPath(), "sonqelra-retab-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "original.musicxml");
            var locked = new ConstrainedMusic(Note.Create("E4", 1), 1, 0);
            var original = new Score([new Track(locked, "Acoustic Guitar (steel)", "Guitar", tablature: new TablatureSettings())], "Original");
            MusicXml.Export(original, path);
            var imported = MusicXml.Import(path).Tracks[0].Music;
            Score Target(Music music) => new([new Track(music, "Acoustic Guitar (steel)", "Guitar", tablature: new TablatureSettings(GuitarConfig.Standard(capo: 2)))], "New");
            Equal("TAB_CONSTRAINT", Throws<TabException>(() => GuitarArranger.Arrange(Target(imported))).Code);
            var reset = new UnconstrainedMusic(imported);
            Equal(true, imported.IterEvents().SequenceEqual(reset.IterEvents()));
            Equal(0, GuitarAnnotations.Expand(reset).Count);
            Equal(true, GuitarAnnotations.Sources(reset).SequenceEqual(GuitarAnnotations.Sources(imported)));
            Equal(2, GuitarArranger.Arrange(Target(reset)).Positions.Single().String);
            Equal(2, GuitarAnnotations.Expand(new ConstrainedMusic(reset, 2))[new TabEventRef(0, 0)].String);
            var source = "import musicxml \"original.musicxml\"\nscore \"New\" {\n track Guitar {\n instrument \"Acoustic Guitar (steel)\"\n tablature { capo 2 }\n play retab(module(\"original\").\"Original\".track.\"Guitar\")\n }\n}";
            var compiled = Compiler.CompileSource(source, Path.Combine(directory, "test.sonqelra")).Scores[0].Score;
            Equal(2, GuitarArranger.Arrange(compiled).Positions.Single().String);
        }
        finally { Directory.Delete(directory, true); }
    }),
    ("Guitar DSL errors", () =>
    {
        string Make(string block, bool percussion = false) => $"score \"x\" {{\n track guitar {{\n instrument \"Acoustic Guitar (steel)\"\n percussion {percussion.ToString().ToLowerInvariant()}\n tablature {{\n{block}\n }}\n play rest(1)\n }}\n}}";
        foreach (var block in new[] { "frets 0", "frets 12\nfrets 20", "capo 23", "tuning dropd", "display unknown", "fingering manual" })
            Throws<SemanticException>(() => Compiler.CompileSource(Make(block), "guitar.sonqelra"));
        var error = Throws<SemanticException>(() => Compiler.CompileSource(Make("frets 22", true), "guitar.sonqelra"));
        Equal("guitar.sonqelra", error.Span.Filename);
        Equal(5, error.Span.Start.Line);
    }),
    ("Shared phase two search fixtures", () =>
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "tablature", "phase2.json");
        using var fixture = JsonDocument.Parse(File.ReadAllText(path));
        Equal(9, fixture.RootElement.GetProperty("contract_version").GetInt32());
        int? NullableInt(JsonElement element) => element.ValueKind == JsonValueKind.Null ? null : element.GetInt32();
        void CheckRef(JsonElement element, TabEventRef? reference)
        {
            if (element.ValueKind == JsonValueKind.Null) { Equal(true, reference is null); return; }
            Equal(new TabEventRef(element[0].GetInt32(), element[1].GetInt32()), reference);
        }
        void CheckSpan(JsonElement element, TabSourceSpan? source)
        {
            if (element.ValueKind == JsonValueKind.Null) { Equal(true, source is null); return; }
            Equal(element.GetProperty("filename").GetString(), source!.Filename);
            Equal(element.GetProperty("start")[0].GetInt32(), source.StartLine);
            Equal(element.GetProperty("start")[1].GetInt32(), source.StartColumn);
            Equal(element.GetProperty("end")[0].GetInt32(), source.EndLine);
            Equal(element.GetProperty("end")[1].GetInt32(), source.EndColumn);
        }
        foreach (var item in fixture.RootElement.GetProperty("cases").EnumerateArray())
        {
            var score = Compiler.CompileSource(item.GetProperty("source").GetString()!, "phase2.sonqelra").Scores[0].Score;
            var track = score.Tracks[0];
            var settings = track.Tablature!;
            var expectedSettings = item.GetProperty("settings");
            Equal(true, expectedSettings.GetProperty("tuning").EnumerateArray().Select(e => e.GetInt32()).SequenceEqual(settings.Guitar.Tuning));
            Equal(expectedSettings.GetProperty("capo").GetInt32(), settings.Guitar.Capo);
            Equal(expectedSettings.GetProperty("frets").GetInt32(), settings.Guitar.Frets);
            Equal(expectedSettings.GetProperty("min_fret").GetInt32(), settings.MinFret);
            Equal(NullableInt(expectedSettings.GetProperty("max_fret")), settings.MaxFret);
            Equal(NullableInt(expectedSettings.GetProperty("preferred_fret")), settings.PreferredFret);
            Equal(expectedSettings.GetProperty("prefer_open").GetBoolean(), settings.PreferOpen);
            var events = track.Music.IterEvents().ToArray();
            var expectedEvents = item.GetProperty("events").EnumerateArray().ToArray();
            Equal(expectedEvents.Length, events.Length);
            for (var i = 0; i < events.Length; i++)
            {
                var e = expectedEvents[i]; var start = e.GetProperty("start"); var duration = e.GetProperty("duration");
                Equal(new Rational(start[0].GetInt64(), start[1].GetInt64()), events[i].Start);
                Equal(new Rational(duration[0].GetInt64(), duration[1].GetInt64()), events[i].Duration);
                Equal(e.GetProperty("midi").GetInt32(), events[i].Pitch.Midi);
                Equal(e.GetProperty("velocity").GetInt32(), events[i].Velocity);
            }
            var locks = GuitarAnnotations.Expand(track.Music);
            var expectedLocks = item.GetProperty("constraints").EnumerateArray().ToArray();
            Equal(expectedLocks.Length, locks.Count);
            foreach (var e in expectedLocks)
            {
                var constraint = locks[new TabEventRef(0, e.GetProperty("event").GetInt32())];
                Equal(NullableInt(e.GetProperty("string")), constraint.String);
                Equal(NullableInt(e.GetProperty("fret")), constraint.Fret);
                Equal(NullableInt(e.GetProperty("min_fret")), constraint.MinFret);
                Equal(NullableInt(e.GetProperty("max_fret")), constraint.MaxFret);
                CheckSpan(e.GetProperty("source"), constraint.Source);
                var expectedSources = e.GetProperty("related_sources").EnumerateArray().ToArray();
                Equal(expectedSources.Length, constraint.RelatedSources.Count);
                for (var i = 0; i < expectedSources.Length; i++) CheckSpan(expectedSources[i], constraint.RelatedSources[i]);
            }
            var budget = item.GetProperty("budget");
            var maxExpansions = budget.TryGetProperty("max_expansions", out var expansions) ? expansions.GetInt64() : 100000;
            int? maxCandidates = budget.TryGetProperty("max_candidates", out var candidates) ? candidates.GetInt32() : null;
            int? maxStates = budget.TryGetProperty("max_states", out var states) ? states.GetInt32() : null;
            var result = PolyphonicGuitarArranger.Arrange(score, maxExpansions: maxExpansions, maxCandidates: maxCandidates, maxStates: maxStates);
            Equal(item.GetProperty("status").GetString(), result.Status);
            Equal(item.GetProperty("optimal").GetBoolean(), result.Optimal);
            Equal(item.GetProperty("expansions").GetInt64(), result.Expansions);
            Equal(item.GetProperty("candidates").GetInt64(), result.Candidates);
            Equal(item.GetProperty("pruned_candidates").GetInt64(), result.PrunedCandidates);
            Equal(item.GetProperty("pruned_states").GetInt64(), result.PrunedStates);
            Equal(item.GetProperty("states_generated").GetInt64(), result.StatesGenerated);
            Equal(item.GetProperty("peak_states").GetInt32(), result.PeakStates);
            Equal(item.GetProperty("code").GetString(), result.Diagnostics.FirstOrDefault()?.Code);
            var expectedDiagnostic = item.GetProperty("diagnostic");
            var diagnostic = result.Diagnostics.FirstOrDefault();
            if (expectedDiagnostic.ValueKind == JsonValueKind.Null) Equal(true, diagnostic is null);
            else
            {
                Equal(expectedDiagnostic.GetProperty("code").GetString(), diagnostic!.Code);
                CheckRef(expectedDiagnostic.GetProperty("ref"), diagnostic.Reference);
                CheckSpan(expectedDiagnostic.GetProperty("source"), diagnostic.Source);
                CheckSpan(expectedDiagnostic.GetProperty("note_source"), diagnostic.NoteSource);
                var expectedRelated = expectedDiagnostic.GetProperty("related").EnumerateArray().ToArray();
                var actualRelated = diagnostic.Related ?? [];
                Equal(expectedRelated.Length, actualRelated.Count);
                for (var i = 0; i < expectedRelated.Length; i++)
                {
                    CheckRef(expectedRelated[i].GetProperty("ref"), actualRelated[i].Reference);
                    CheckSpan(expectedRelated[i].GetProperty("source"), actualRelated[i].Source);
                    CheckSpan(expectedRelated[i].GetProperty("note_source"), actualRelated[i].NoteSource);
                }
            }
            var positions = item.GetProperty("positions");
            if (positions.ValueKind == JsonValueKind.Null) Equal(true, result.Arrangement is null);
            else
            {
                var expected = positions.EnumerateArray().Select(p => new TabPosition(p[0].GetInt32(), p[1].GetInt32())).ToArray();
                Equal(true, expected.SequenceEqual(result.Arrangement!.Positions));
                Equal(item.GetProperty("cost").GetInt64(), result.Arrangement.Cost);
            }
            if (item.TryGetProperty("xml_notes", out var expectedXml))
            {
                var xmlPath = Path.Combine(Path.GetTempPath(), $"phase2-fixture-{Guid.NewGuid()}.musicxml");
                try
                {
                    MusicXml.Export(score, xmlPath, new Dictionary<int, TabArrangement> { [0] = result.Arrangement! });
                    var xml = XDocument.Load(xmlPath);
                    var divisions = int.Parse(xml.Descendants("divisions").First().Value);
                    var actual = xml.Descendants("part").Single().Elements("measure").SelectMany(measure =>
                        measure.Elements("note").Select(note => (Measure: int.Parse(measure.Attribute("number")!.Value), Note: note))).ToArray();
                    var expected = expectedXml.EnumerateArray().ToArray();
                    Equal(expected.Length, actual.Length);
                    for (var i = 0; i < expected.Length; i++)
                    {
                        var (measure, note) = actual[i];
                        var e = expected[i];
                        Equal(e.GetProperty("measure").GetInt32(), measure);
                        var duration = e.GetProperty("duration");
                        Equal(new Rational(duration[0].GetInt64(), duration[1].GetInt64()),
                            new Rational(int.Parse(note.Element("duration")!.Value), divisions));
                        Equal(e.GetProperty("voice").GetInt32(), int.Parse(note.Element("voice")!.Value));
                        Equal(e.GetProperty("chord").GetBoolean(), note.Element("chord") is not null);
                        Equal(string.Join(',', e.GetProperty("ties").EnumerateArray().Select(t => t.GetString())),
                            string.Join(',', note.Elements("tie").Select(t => (string?)t.Attribute("type"))));
                        var pitch = note.Element("pitch");
                        var expectedPitch = e.GetProperty("pitch");
                        if (expectedPitch.ValueKind == JsonValueKind.Null) Equal(true, pitch is null);
                        else
                        {
                            Equal(expectedPitch[0].GetString(), pitch!.Element("step")!.Value);
                            Equal(expectedPitch[1].GetInt32(), int.Parse(pitch.Element("alter")?.Value ?? "0"));
                            Equal(expectedPitch[2].GetInt32(), int.Parse(pitch.Element("octave")!.Value));
                            Equal(e.GetProperty("string").GetInt32(), int.Parse(note.Descendants("string").Single().Value));
                            Equal(e.GetProperty("fret").GetInt32(), int.Parse(note.Descendants("fret").Single().Value));
                        }
                    }
                }
                finally { File.Delete(xmlPath); }
            }
        }
        var invalidPath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "tablature", "phase2-invalid.json");
        using var invalidFixture = JsonDocument.Parse(File.ReadAllText(invalidPath));
        Equal(1, invalidFixture.RootElement.GetProperty("contract_version").GetInt32());
        foreach (var item in invalidFixture.RootElement.GetProperty("cases").EnumerateArray())
        {
            var score = Compiler.CompileSource(item.GetProperty("source").GetString()!, "invalid.sonqelra").Scores[0].Score;
            var error = Throws<TabException>(() => PolyphonicGuitarArranger.Arrange(score));
            Equal(item.GetProperty("status").GetString(), error.Status);
            Equal(item.GetProperty("code").GetString(), error.Code);
            CheckRef(item.GetProperty("ref"), error.Reference);
            CheckSpan(item.GetProperty("source_span"), error.Diagnostic.Source);
            CheckSpan(item.GetProperty("note_span"), error.Diagnostic.NoteSource);
        }
    }),
    ("Guitar DSL composition constraints", () =>
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "tablature", "phase2.sonqelra");
        var compiled = Compiler.CompileSource(File.ReadAllText(path), path);
        var score = compiled.Scores[0].Score;
        var constraints = GuitarAnnotations.Expand(score.Tracks[0].Music);
        Equal("6,2,2,2,2", string.Join(',', Enumerable.Range(0, 5).Select(i => constraints[new(0, i)].String)));
        var result = PolyphonicGuitarArranger.Arrange(score);
        Equal("success", result.Status);
        Equal("6,2,2,2,2", string.Join(',', result.Arrangement!.Positions.Select(p => p.String)));
        const string conflict = """
            score "Conflict" {
              let first = tab(note(E4, 1), string: 1, fret: 0)
              let second = tab(note(E4, 1), string: 1, fret: 0)
              track Guitar {
                instrument "Acoustic Guitar (steel)"
                tablature { frets 22 }
                play first | second
              }
            }
            """;
        var failed = PolyphonicGuitarArranger.Arrange(Compiler.CompileSource(conflict, "original.sonqelra").Scores[0].Score);
        Equal("no_solution", failed.Status);
        Equal(new TabEventRef(0, 1), failed.Diagnostics.Single().Reference);
        Equal("original.sonqelra", failed.Diagnostics.Single().Source!.Filename);
        Equal(3, failed.Diagnostics.Single().Source!.StartLine);
        Equal(new TabEventRef(0, 0), failed.Diagnostics.Single().Related!.Single().Reference);
        Equal(2, failed.Diagnostics.Single().Related!.Single().Source!.StartLine);
        const string nested = """
            score "Nested" {
              let first = tab(note(E4, 1), string: 1)
              let second = tab(first, string: 2)
              track Guitar {
                instrument "Acoustic Guitar (steel)"
                tablature { frets 22 }
                play second
              }
            }
            """;
        var error = Throws<TabException>(() => GuitarArranger.Arrange(Compiler.CompileSource(nested, "nested.sonqelra").Scores[0].Score));
        Equal(new TabEventRef(0, 0), error.Diagnostic.Reference);
        Equal("2,3", string.Join(',', new[] { error.Diagnostic.Source!.StartLine, error.Diagnostic.Related!.Single().Source!.StartLine }.Order()));
        const string locations = """
            score "Locations" {
              let sound = note(E4, 1)
              let first = tab(sound, string: 1)
              let second = tab(sound, string: 1)
              track Guitar {
                instrument "Acoustic Guitar (steel)"
                tablature { frets 22 }
                play first | second
              }
            }
            """;
        var d = PolyphonicGuitarArranger.Arrange(Compiler.CompileSource(locations, "locations.sonqelra").Scores[0].Score).Diagnostics.Single();
        Equal(4, d.Source!.StartLine);
        Equal(2, d.NoteSource!.StartLine);
        Equal(3, d.Related!.Single().Source!.StartLine);
        Equal(2, d.Related!.Single().NoteSource!.StartLine);
        const string origins = """
            score "Nested origins" {
              let sound = note(E4, 1)
              let ranged = tab(sound, min_fret: 0)
              let first = tab(ranged, string: 1)
              let second = tab(sound, string: 1)
              track Guitar {
                instrument "Acoustic Guitar (steel)"
                tablature { frets 22 }
                play first | second
              }
            }
            """;
        var nestedDiagnostic = PolyphonicGuitarArranger.Arrange(Compiler.CompileSource(origins, "origins.sonqelra").Scores[0].Score).Diagnostics.Single();
        Equal(5, nestedDiagnostic.Source!.StartLine);
        Equal("3,4", string.Join(',', nestedDiagnostic.Related!.Select(r => r.Source!.StartLine).Order()));
    }),
    ("Guitar imported constraint sources", () =>
    {
        var sharedPath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "tablature", "source-locations.musicxml");
        var sharedSources = GuitarAnnotations.Sources(MusicXml.Import(sharedPath).Tracks[0].Music).Values.ToArray();
        Equal(2, sharedSources.Length);
        Equal((6, 6, 6, 7), (sharedSources[0].StartLine, sharedSources[0].StartColumn, sharedSources[0].EndLine, sharedSources[0].EndColumn));
        Equal((7, 6, 7, 7), (sharedSources[1].StartLine, sharedSources[1].StartColumn, sharedSources[1].EndLine, sharedSources[1].EndColumn));
        var directory = Path.Combine(Path.GetTempPath(), $"tab-import-{Guid.NewGuid()}");
        Directory.CreateDirectory(directory);
        try
        {
            var xmlSource = Path.Combine(directory, "source-locations.musicxml");
            File.Copy(sharedPath, xmlSource);
            const string xmlModule = """
                import musicxml "source-locations.musicxml"
                score "Destination" {
                  track Guitar {
                    instrument "Acoustic Guitar (steel)"
                    tablature { frets 22 }
                    play module("source-locations")."source-locations".track."Guitar"
                  }
                  export musicxml "out.musicxml"
                }
                """;
            var xmlCompiled = Compiler.CompileSource(xmlModule, Path.Combine(directory, "main.sonqelra"));
            var xmlError = Throws<ExportException>(() => Exports.Execute(xmlCompiled, directory));
            Equal(xmlSource, xmlError.Span.Filename);
            Equal((7, 6), (xmlError.Span.Start.Line, xmlError.Span.Start.Column));
            var xmlRelated = xmlError.Diagnostic!.Related!.Single().Source!;
            Equal((6, 6), (xmlRelated.StartLine, xmlRelated.StartColumn));
            Equal(false, File.Exists(Path.Combine(directory, "out.musicxml")));
            foreach (var name in new[] { "first", "second" })
                File.WriteAllText(Path.Combine(directory, name + ".sonqelra"),
                    $"score \"{name}\" {{\n track Original {{\n instrument \"Acoustic Guitar (steel)\"\n play tab(note(E4, 1), string: 1, fret: 0)\n }}\n}}");
            const string source = """
                import sonqelra "first.sonqelra"
                import sonqelra "second.sonqelra"
                score "Destination" {
                  track Guitar {
                    instrument "Electric Guitar (clean)"
                    tablature { frets 12 }
                    play module("first")."first".track."Original" | module("second")."second".track."Original"
                  }
                  export musicxml "conflict.musicxml"
                }
                """;
            var compiled = Compiler.CompileSource(source, Path.Combine(directory, "main.sonqelra"));
            var score = compiled.Scores[0].Score;
            Equal("Electric Guitar (clean)", score.Tracks[0].Instrument);
            Equal(12, score.Tracks[0].Tablature!.Guitar.Frets);
            var diagnostic = PolyphonicGuitarArranger.Arrange(score).Diagnostics.Single();
            Equal(Path.Combine(directory, "second.sonqelra"), diagnostic.Source!.Filename);
            Equal(Path.Combine(directory, "first.sonqelra"), diagnostic.Related!.Single().Source!.Filename);
            var error = Throws<ExportException>(() => Exports.Execute(compiled, directory));
            Equal(Path.Combine(directory, "second.sonqelra"), error.Span.Filename);
            Equal(Path.Combine(directory, "first.sonqelra"), error.Diagnostic!.Related!.Single().Source!.Filename);
            Equal(false, File.Exists(Path.Combine(directory, "conflict.musicxml")));
        }
        finally { Directory.Delete(directory, true); }
    }),
    ("Guitar hard fret range and preferences", () =>
    {
        Score Make(TablatureSettings settings) => new([new Track(Note.Create("E4", 1), "Acoustic Guitar (steel)", "Guitar", tablature: settings)], "Tab");
        Equal(5, GuitarArranger.Arrange(Make(new(preferredFret: 4))).Positions[0].Fret);
        Equal(0, GuitarArranger.Arrange(Make(new(preferredFret: 4, preferOpen: true))).Positions[0].Fret);
        Equal(0, GuitarArranger.Arrange(Make(new(maxFret: 0, preferredFret: 5))).Positions[0].Fret);
        Equal(5, GuitarArranger.Arrange(Make(new(minFret: 5, maxFret: 5))).Positions[0].Fret);
        var locks = new Dictionary<TabEventRef, TabConstraints> { [new(0, 0)] = new(1, 0) };
        Equal("TAB_CONSTRAINT", Throws<TabException>(() => GuitarArranger.Arrange(Make(new(minFret: 5)), constraints: locks)).Code);
        Throws<ArgumentOutOfRangeException>(() => new TablatureSettings(minFret: 7, maxFret: 5));
        const string source = """
            score "Options" {
              track Guitar {
                instrument "Acoustic Guitar (steel)"
                tablature {
                  frets 12
                  min_fret 0
                  max_fret 0
                  preferred_fret 5
                  prefer_open true
                }
                play note(E4, 1)
              }
            }
            """;
        Equal(0, GuitarArranger.Arrange(Compiler.CompileSource(source).Scores[0].Score).Positions[0].Fret);
        Throws<SemanticException>(() => Compiler.CompileSource(source.Replace("min_fret 0", "min_fret 1")));
        Throws<SemanticException>(() => Compiler.CompileSource(source.Replace("prefer_open true", "prefer_open maybe")));
        const string fragment = """
            score "Fragment" {
              let range = tab(note(E4, 1), min_fret: 5, max_fret: 6)
              let locked = tab(range, string: 2)
              track Guitar {
                instrument "Acoustic Guitar (steel)"
                tablature { frets 22 }
                play repeat(locked, 2)
              }
            }
            """;
        var fragmentScore = Compiler.CompileSource(fragment).Scores[0].Score;
        var fragmentResult = GuitarArranger.Arrange(fragmentScore);
        Equal("2:5,2:5", string.Join(',', fragmentResult.Positions.Select(p => $"{p.String}:{p.Fret}")));
        var fragmentLocks = GuitarAnnotations.Expand(fragmentScore.Tracks[0].Music);
        Equal(true, fragmentLocks.Values.All(c => c.String == 2 && c.MinFret == 5 && c.MaxFret == 6));
        var conflict = new ConstrainedMusic(new ConstrainedMusic(Note.Create("E4", 1), minFret: 5), maxFret: 3);
        var conflictingScore = new Score([new Track(conflict, "Acoustic Guitar (steel)", "Guitar", tablature: new TablatureSettings())], "Conflict");
        Equal("TAB_CONSTRAINT", Throws<TabException>(() => GuitarArranger.Arrange(conflictingScore)).Code);
        foreach (var bad in new[] { "tab(note(E4, 1))", "tab(note(E4, 1), fret: 0)",
                     "tab(note(E4, 1), min_fret: 7, max_fret: 3)" })
            Throws<SemanticException>(() => Compiler.CompileSource(fragment.Replace("tab(note(E4, 1), min_fret: 5, max_fret: 6)", bad)));
    }),
    ("Guitar composition constraints", () =>
    {
        var locked = new ConstrainedMusic(Note.Create("E4", 1), 2);
        var music = (locked + Note.Create("F4", 1)).Repeat(2).Transpose(1);
        var annotations = GuitarAnnotations.Expand(music);
        Equal(2, annotations.Count);
        Equal(new TabConstraints(2), annotations[new(0, 0)]);
        Equal(new TabConstraints(2), annotations[new(0, 2)]);
        var settings = new TablatureSettings();
        Score Make(Music value) => new([new Track(value, "Acoustic Guitar (steel)", "Guitar", tablature: settings)], "Guitar");
        var result = GuitarArranger.Arrange(Make(music));
        Equal(new TabPosition(2, 6), result.Positions[0]);
        Equal(new TabPosition(2, 6), result.Positions[2]);
        var fixedPosition = new ConstrainedMusic(Note.Create("E4", 1), 1, 0);
        Equal("TAB_CONSTRAINT", Throws<TabException>(() => GuitarArranger.Arrange(Make(fixedPosition.Transpose(1)))).Code);
        var conflict = new Dictionary<TabEventRef, TabConstraints> { [new(0, 0)] = new(2, 5) };
        Equal("TAB_CONSTRAINT", Throws<TabException>(() => GuitarArranger.Arrange(Make(fixedPosition), constraints: conflict)).Code);
        var duplicate = new ConstrainedMusic(Note.Create("E4", 1), 1) | new ConstrainedMusic(Note.Create("E4", 1), 2);
        Equal(new TabConstraints(1), GuitarAnnotations.Expand(duplicate)[new(0, 0)]);
        Equal(new TabConstraints(2), GuitarAnnotations.Expand(duplicate)[new(0, 1)]);
        var custom = new ConstrainedMusic(new OutOfOrderMusic(), 2);
        Equal(2, GuitarAnnotations.Expand(custom).Count);
        Equal(2, GuitarArranger.Arrange(Make(custom)).Positions.Count);
    }),
    ("Budgeted polyphonic guitar", () =>
    {
        var settings = new TablatureSettings();
        Score Make(Music value) => new([new Track(value, "Acoustic Guitar (steel)", "Guitar", tablature: settings)], "Guitar");
        var music = new ConstrainedMusic(Note.Create("E4", 2), 1, 0) |
                    new ConstrainedMusic(Note.Create("E4", 1), 2, 5);
        var result = PolyphonicGuitarArranger.Arrange(Make(music));
        Equal("success", result.Status);
        Equal(true, result.Optimal);
        Equal(new TabPosition(1, 0), result.Arrangement!.Positions[0]);
        Equal(new TabPosition(2, 5), result.Arrangement.Positions[1]);
        var conflict = new ConstrainedMusic(Note.Create("E4", 2), 1, 0) |
                       new ConstrainedMusic(Note.Create("E4", 1), 1, 0);
        Equal("no_solution", PolyphonicGuitarArranger.Arrange(Make(conflict)).Status);
        var sequential = new ConstrainedMusic(Note.Create("E4", 1), 1, 0) +
                         new ConstrainedMusic(Note.Create("E4", 1), 1, 0);
        Equal("success", PolyphonicGuitarArranger.Arrange(Make(sequential)).Status);
        var limited = PolyphonicGuitarArranger.Arrange(Make(sequential), maxExpansions: 1);
        Equal("budget_exhausted", limited.Status);
        Equal(false, limited.Optimal);
        Equal(true, limited.Arrangement is null);
        Equal(1L, limited.Expansions);
        var single = Make(Note.Create("E4", 1));
        var partial = PolyphonicGuitarArranger.Arrange(single, maxExpansions: 1);
        Equal("success", partial.Status);
        Equal(false, partial.Optimal);
        Equal("TAB_BUDGET_EXHAUSTED", partial.Diagnostics.Single().Code);
        Equal(true, PolyphonicGuitarArranger.Arrange(single, maxCandidates: 1).PrunedCandidates > 0);
        Equal(true, PolyphonicGuitarArranger.Arrange(single, maxStates: 1).PrunedStates > 0);
        var zeroStates = PolyphonicGuitarArranger.Arrange(single, maxStates: 0);
        Equal("success", zeroStates.Status);
        Equal(false, zeroStates.Optimal);
        Equal("budget_exhausted", PolyphonicGuitarArranger.Arrange(
            Make(Note.Create("E4", 1) | Note.Create("E4", 1)), maxCandidates: 1).Status);
        var path = Path.Combine(Path.GetTempPath(), $"poly-tab-{Guid.NewGuid()}.musicxml");
        try
        {
            MusicXml.Export(Make(music), path);
            var xml = XDocument.Load(path);
            var notes = xml.Descendants("note").Where(x => x.Element("pitch") is not null).ToArray();
            Equal(2, notes.Length);
            Equal("1,2", string.Join(',', notes.Select(x => x.Descendants("string").Single().Value)));
            Equal(1, xml.Descendants("backup").Count());
            MusicXml.Export(Make(music), path, new Dictionary<int, TabArrangement> { [0] = result.Arrangement });
            File.Delete(path);
            Equal("TAB_NO_SOLUTION", Throws<TabException>(() => MusicXml.Export(Make(conflict), path)).Code);
            Equal(false, File.Exists(path));
            var invalid = new TabArrangement(0, settings, conflict.Duration, conflict.IterEvents(),
                [new(1, 0), new(1, 0)], 0, declarations: [new(1, 0), new(1, 0)], effectiveConstraints: [new(1, 0), new(1, 0)]);
            Equal("TAB_STRING_CONFLICT", Throws<TabException>(() => MusicXml.Export(Make(conflict), path,
                new Dictionary<int, TabArrangement> { [0] = invalid })).Code);
            Equal(false, File.Exists(path));
            var cached = GuitarArranger.Arrange(Make(Note.Create("E4", 1)));
            var changed = Make(new ConstrainedMusic(Note.Create("E4", 1), 1, 0));
            Equal("TAB_STALE", Throws<TabException>(() => MusicXml.Export(changed, path,
                new Dictionary<int, TabArrangement> { [0] = cached })).Code);
            var ranged = Make(new ConstrainedMusic(Note.Create("E4", 1), minFret: 0, maxFret: 5));
            var rangedResult = GuitarArranger.Arrange(ranged);
            var narrower = Make(new ConstrainedMusic(Note.Create("E4", 1), minFret: 0, maxFret: 4));
            Equal("TAB_STALE", Throws<TabException>(() => MusicXml.Export(narrower, path,
                new Dictionary<int, TabArrangement> { [0] = rangedResult })).Code);
            var manual = Make(Note.Create("E4", 1));
            var manualLocks = new Dictionary<TabEventRef, TabConstraints> { [new(0, 0)] = new(2, 5) };
            var manualResult = GuitarArranger.Arrange(manual, constraints: manualLocks);
            Equal(new TabConstraints(2, 5), manualResult.EffectiveConstraints![0]);
            var altered = new TabArrangement(0, settings, manualResult.Duration, manualResult.Events, [new(1, 0)],
                manualResult.Cost, declarations: manualResult.Declarations, effectiveConstraints: manualResult.EffectiveConstraints);
            Equal("TAB_CONSTRAINT", Throws<TabException>(() => MusicXml.Export(manual, path,
                new Dictionary<int, TabArrangement> { [0] = altered })).Code);
            MusicXml.Export(Make(Note.Create("E2", 6) | Note.Create("E4", 6)), path);
            var measures = XDocument.Load(path).Descendants("measure").ToArray();
            Equal(2, measures.Length);
            foreach (var measure in measures)
            {
                var chordNotes = measure.Elements("note").Where(n => n.Element("pitch") is not null).ToArray();
                Equal(2, chordNotes.Length);
                Equal(true, chordNotes[0].Element("chord") is null);
                Equal(true, chordNotes[1].Element("chord") is not null);
                Equal("1,1", string.Join(',', chordNotes.Select(n => n.Element("voice")!.Value)));
                Equal(true, measure.Element("backup") is null);
            }
            var tiedUnison = new ConstrainedMusic(Note.Create("E4", 6), 1, 0) |
                             new ConstrainedMusic(Note.Create("E4", 6), 2, 5);
            MusicXml.Export(Make(tiedUnison), path);
            var imported = MusicXml.Import(path);
            var importedNotes = imported.Tracks[0].Music.IterEvents().ToArray();
            Equal(2, importedNotes.Length);
            Equal(true, importedNotes.All(n => n.Duration == 6));
            var importedLocks = GuitarAnnotations.Expand(imported.Tracks[0].Music);
            Equal(new TabConstraints(1, 0), importedLocks[new(0, 0)]);
            Equal(new TabConstraints(2, 5), importedLocks[new(0, 1)]);
            Equal(true, importedLocks.Values.All(c => c.Source!.Filename == path && c.RelatedSources.Count == 1));
            var arranged = PolyphonicGuitarArranger.Arrange(Make(imported.Tracks[0].Music));
            Equal("1,2", string.Join(',', arranged.Arrangement!.Positions.Select(p => p.String)));
            foreach (var missing in new[] { "start", "stop" })
            {
                MusicXml.Export(Make(new ConstrainedMusic(Note.Create("E4", 6), 2, 5)), path);
                var partialXml = XDocument.Load(path);
                var fragment = partialXml.Descendants("note").First(n => n.Elements("tie").Any(t => (string?)t.Attribute("type") == missing));
                fragment.Element("notations")!.Element("technical")!.Remove();
                partialXml.Save(path);
                var lockPosition = GuitarAnnotations.Expand(MusicXml.Import(path).Tracks[0].Music).Single().Value;
                Equal(new TabConstraints(2, 5), lockPosition);
            }
            MusicXml.Export(Make(new ConstrainedMusic(Note.Create("E2", 1), 6, 0) | Note.Create("E4", 1)), path);
            var mixedXml = XDocument.Load(path);
            mixedXml.Descendants("note").First(n => n.Element("pitch")?.Element("octave")?.Value == "4")
                .Element("notations")!.Element("technical")!.Remove();
            mixedXml.Save(path);
            var mixedMusic = MusicXml.Import(path).Tracks[0].Music;
            Equal(1, GuitarAnnotations.Expand(mixedMusic).Count);
            var mixed = PolyphonicGuitarArranger.Arrange(Make(mixedMusic));
            Equal("success", mixed.Status);
            Equal(new TabPosition(6, 0), mixed.Arrangement!.Positions[0]);
            Equal(true, mixed.Arrangement.Positions[1].String != 6);
            MusicXml.Export(Make(new ConstrainedMusic(Note.Create("E4", 1), 1, 0) |
                                 new ConstrainedMusic(Note.Create("E4", 1), 2, 5)), path);
            var collisionXml = XDocument.Load(path);
            var collisionNotes = collisionXml.Descendants("note").Where(n => n.Element("pitch") is not null).ToArray();
            collisionNotes[1].Descendants("string").Single().Value = "1";
            collisionNotes[1].Descendants("fret").Single().Value = "0";
            collisionXml.Save(path);
            var sourceMusic = MusicXml.Import(path).Tracks[0].Music;
            var importedConflict = PolyphonicGuitarArranger.Arrange(Make(sourceMusic)).Diagnostics.Single();
            Equal(path, importedConflict.Source!.Filename);
            Equal(path, importedConflict.NoteSource!.Filename);
            Equal(path, importedConflict.Related!.Single().Source!.Filename);
            Equal(true, importedConflict.Source.StartLine > 0);
        }
        finally { File.Delete(path); }
    }),
    ("Guitar custom event identity", () =>
    {
        var settings = new TablatureSettings();
        var score = new Score([new Track(new OutOfOrderMusic(), "Acoustic Guitar (steel)", "Guitar", tablature: settings)], "Custom");
        var locks = new Dictionary<TabEventRef, TabConstraints> { [new(0, 0)] = new(2, 5), [new(0, 1)] = new(1, 0) };
        var result = GuitarArranger.Arrange(score, constraints: locks);
        Equal(new TabPosition(2, 5), result.Positions[0]);
        Equal(new TabPosition(1, 0), result.Positions[1]);
        Equal(5L, result.Cost);
        Equal("success", result.Status);
        Equal(0, result.Diagnostics.Count);
    }),
    ("Guitar MIDI playback unchanged", () =>
    {
        Music music = Note.Create("E2", 1) + Note.Create("F#4", 1) + new Rest(1) + Note.Create("G4", 2);
        Music annotated = new ConstrainedMusic(Note.Create("E2", 1), 6, 0) + new ConstrainedMusic(Note.Create("F#4", 1), minFret: 2) + new Rest(1) + Note.Create("G4", 2);
        var plain = new Score([new Track(music, "Acoustic Guitar (steel)", "Guitar")], "Playback");
        var tab = new Score([new Track(annotated, "Acoustic Guitar (steel)", "Guitar", tablature: new TablatureSettings())], "Playback");
        var p1 = Path.Combine(Path.GetTempPath(), $"plain-{Guid.NewGuid()}.mid");
        var p2 = Path.Combine(Path.GetTempPath(), $"tab-{Guid.NewGuid()}.mid");
        try
        {
            Midi.Export(plain, p1); Midi.Export(tab, p2);
            Equal(true, File.ReadAllBytes(p1).SequenceEqual(File.ReadAllBytes(p2)));
        }
        finally { File.Delete(p1); File.Delete(p2); }
    }),
    ("Phase four MIDI technique playback and channel protection", () =>
    {
        Music music = GuitarTechniques.Bend(Note.Create("E4", 1), 66, release: true) |
                      GuitarTechniques.Bend(Note.Create("G4", 1), 69);
        var score = new Score([new Track(music, "Acoustic Guitar (steel)", "Guitar")], "Bends");
        var plainPath = Path.Combine(Path.GetTempPath(), $"plain-{Guid.NewGuid()}.mid");
        var path = Path.Combine(Path.GetTempPath(), $"techniques-{Guid.NewGuid()}.mid");
        try
        {
            Midi.Export(score, plainPath);
            var plain = ReadMidiEvents(plainPath);
            Equal(0, plain.Count(item => item.High == 0xE0));
            Equal(1, plain.Where(item => item.High == 0x90).Select(item => item.Channel).Distinct().Count());

            Midi.Export(score, path, techniquePlayback: true, bendRange: 2);
            var events = ReadMidiEvents(path);
            var noteOns = events.Where(item => item.High == 0x90).ToArray();
            Equal(2, noteOns.Select(item => item.Channel).Distinct().Count());
            Equal(false, noteOns.Any(item => item.Channel == 9));
            var wheels = events.Where(item => item.High == 0xE0)
                .Select(item => (item.B << 7) + item.A - 8192).ToArray();
            Equal(8191, wheels.Max());
            Equal(true, wheels.Count(value => value == 0) >= 6);
            var sensitivity = events.Where(item => item.High == 0xB0 && item.A == 6)
                .Select(item => $"{item.Channel}:{item.B}").OrderBy(x => x).ToArray();
            Equal("0:2,1:2", string.Join(',', sensitivity));
        }
        finally { File.Delete(plainPath); File.Delete(path); }

        var range = new Score([new Track(GuitarTechniques.Bend(Note.Create("E4", 1), 68), "Piano", "Piano")], "Range");
        var rangePath = Path.Combine(Path.GetTempPath(), $"range-{Guid.NewGuid()}.mid");
        try
        {
            var error = Throws<TabException>(() => Midi.Export(range, rangePath, techniquePlayback: true, bendRange: 1));
            Equal("TAB_MIDI_BEND_RANGE", error.Code);
        }
        finally { File.Delete(rangePath); }

        Music channels = GuitarTechniques.Bend(Note.Create("C4", 1), 62);
        for (var index = 0; index < 15; index++) channels |= GuitarTechniques.Bend(Note.Create("D4", 1), 64);
        var crowded = new Score([new Track(channels, "Piano", "Piano")], "Channels");
        var crowdedPath = Path.Combine(Path.GetTempPath(), $"channels-{Guid.NewGuid()}.mid");
        try
        {
            var error = Throws<TabException>(() => Midi.Export(crowded, crowdedPath, techniquePlayback: true));
            Equal("TAB_MIDI_CHANNELS", error.Code);
        }
        finally { File.Delete(crowdedPath); }

        var explicitBend = new Score([new Track(GuitarTechniques.Bend(Note.Create("E4", 1), 66), "Piano", "Piano",
            controls: [new PitchBend(0, 0)])], "Conflict");
        var conflictPath = Path.Combine(Path.GetTempPath(), $"conflict-{Guid.NewGuid()}.mid");
        try
        {
            var error = Throws<TabException>(() => Midi.Export(explicitBend, conflictPath, techniquePlayback: true));
            Equal("TAB_MIDI_BEND_CONFLICT", error.Code);
        }
        finally { File.Delete(conflictPath); }
    }),
    ("Phase four inspect JSON matches the shared schema", () =>
    {
        var source = """
                     score "Inspect" {
                      track Guitar {
                       instrument "Acoustic Guitar (steel)"
                       tablature {
                     tuning standard
                     display tab
                     }
                       play hammer_on(tab(note(E4, 1), string: 1, fret: 0), tab(note(G4, 1), string: 1, fret: 3))
                      }
                     }
                     """;
        var path = Path.Combine(Path.GetTempPath(), $"phase4-inspect-{Guid.NewGuid()}.musicxml");
        try
        {
            using var report = JsonDocument.Parse(Inspect.InspectSource(source, "inspect.sonqelra", path));
            Equal("sonqelra-inspect/1", report.RootElement.GetProperty("schema").GetString());
            Equal("written", report.RootElement.GetProperty("musicxml").GetProperty("status").GetString());
            Equal(true, File.Exists(path));
            var track = report.RootElement.GetProperty("scores")[0].GetProperty("tracks")[0];
            Equal("success", track.GetProperty("status").GetString());
            Equal(true, track.GetProperty("optimal").GetBoolean());
            Equal("1:0", $"{track.GetProperty("positions")[0].GetProperty("string").GetInt32()}:" +
                         $"{track.GetProperty("positions")[0].GetProperty("fret").GetInt32()}");
            Equal("hammer_on", track.GetProperty("connections")[0].GetProperty("kind").GetString());
            var support = report.RootElement.GetProperty("support").EnumerateArray()
                .ToDictionary(item => item.GetProperty("technique").GetString()!, item => item.GetProperty("midi").GetString());
            Equal("yes", support["bend"]);
            Equal("unsupported", support["artificial_harmonic"]);
        }
        finally { File.Delete(path); }
    }),
    ("Rational and pitch", () =>
    {
        Equal(new Rational(1, 2), new Rational(2, 4));
        Equal(new Rational(5, 6), new Rational(1, 2) + new Rational(1, 3));
        for (int i = 0; i < 128; i++)
        {
            Equal(i, Pitch.FromMidi(i).Midi);
            Equal(i, Pitch.FromMidi(i, Spelling.Flat).Midi);
        }

        Equal("Db4", Pitch.Parse("Db4").Transpose(0).Name);
        Equal("C#4", Pitch.Parse("Db4").Transpose(12).Transpose(-12).Name);
    }),
    ("Music composition", () =>
    {
        Music music = (Note.Create("C4", 1) + new Rest(new Rational(1, 2)) + Note.Create("D4", 1)).Repeat(2);
        Equal((Rational)5, music.Duration);
        Equal("0,3/2,5/2,4", string.Join(',', music.IterEvents().Select(e => e.Start)));
        Equal((Rational)2, (Note.Create("C4", 1) | Note.Create("E4", 2)).Duration);
        var lazy = Note.Create("C9", 1).Transpose(12);
        Throws<ArgumentOutOfRangeException>(() => lazy.Events());
    }),
    ("Lazy event expansion", () =>
    {
        var first = new CountingMusic();
        var second = new CountingMusic();
        Music music = new Sequence([first, second]).Repeat(2).Transpose(1);
        var iterator = music.IterEvents();
        Equal(0, first.Enumerations);
        Equal(0, second.Enumerations);
        var one = iterator.Take(1).Single();
        Equal(61, one.Pitch.Midi);
        Equal(1, first.Enumerations);
        Equal(0, second.Enumerations);
        var infinite = new InfiniteMusic();
        Equal(3, (new Sequence([infinite, second])).IterEvents().Take(3).Count());
        Equal(0, second.Enumerations);
    }),
    ("Language arrays and pipeline", () =>
    {
        var result = Compiler.CompileSource("""
                                            score "Example" {
                                             meter 4/4
                                             fn build(root: Pitch) -> Music {
                                              let pattern = [root, root + 4st, root + 7st,]
                                              return chord(pattern, velocity: 100, duration: 1/2) + sequence(pattern, duration: 1/8)
                                             }
                                             let part = build(C4)
                                               |> repeat(2)
                                             track piano {
                                              instrument "Piano"
                                              play part
                                             }
                                            }
                                            """);
        var score = result.Scores[0].Score;
        Equal(4, score.MeterMap.Meter[0].Signature.Numerator);
        Equal(4, score.MeterMap.Meter[0].Signature.Denominator);
        Equal((Rational)7, score.Tracks[0].Music.Duration);
        Equal("0,0,0,2,5/2,3", string.Join(',', score.Tracks[0].Music.IterEvents().Take(6).Select(e => e.Start)));
    }),
    ("Diagnostics", () =>
    {
        var e = Throws<SemanticException>(() =>
            Compiler.CompileSource("score \"x\" {\n tempo 100\n tempo 120\n}", "bad.sonqelra"));
        Equal(3, e.Span.Start.Line);
        Equal(2, e.Span.Start.Column);
        Throws<ParseException>(() => Compiler.CompileSource("score \"x\" {\n let x = note(C4, 1,)\n}"));
        Throws<SemanticException>(() =>
            Compiler.CompileSource("score \"x\" {\n fn bad(x: Pitch) -> Music {\n return x\n }\n}"));
    }),
    ("Language semantic rejection", () =>
    {
        string[] invalid =
        [
            "let x = chord([C4], duration: 1/4, duration: 1/8)", "let x = chord([C4], 1/4)",
            "let x = chord([C4], duration: 1/4, bogus: 1)", "let x = chord(duration: 1/4, [C4])", "let x = []",
            "let x = [C4, 2]", "fn bad(x: Pitch) -> Music {\n return missing(x)\n }",
            "fn bad(x: Pitch) -> Music {\n return x\n }"
        ];
        foreach (var body in invalid)
        {
            var source = $"score \"x\" {{\n{body}\n track t {{\n instrument \"Piano\"\n play rest(1)\n }}\n}}";
            Throws<SemanticException>(() => Compiler.CompileSource(source));
        }

        Throws<SemanticException>(() => Compiler.CompileSource("score \"x\" {\n melody m {\n rest:1/4@5\n }\n}"));
    }),
    ("Import formats and nested scripts", () =>
    {
        var dir = Path.Combine(Path.GetTempPath(), "sonqelra-import-" + Guid.NewGuid());
        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        try
        {
            var music = (new Rest(3) + Note.Create("Db4", 2)) | Note.Create("G4", new Rational(1, 3));
            var score = new Score([new Track(music, "Flute", "Melody")], "Source",
                new TempoMap([(0, 120), (new Rational(1, 3), 90)]),
                new MeterMap([(0, new TimeSignature(4, 4)), (4, new TimeSignature(3, 4))]));
            var xml = Path.Combine(dir, "part.musicxml");
            MusicXml.Export(score, xml);
            var imported = MusicXml.Import(xml);
            string Events(Score s) => string.Join(";", s.Tracks[0].Music.IterEvents()
                .OrderBy(e => e.Start).ThenBy(e => e.Pitch.Midi).Select(e => $"{e.Start}:{e.Duration}:{e.Pitch.Midi}"));
            Equal(Events(score), Events(imported));
            Equal((Rational)90, imported.TempoMap.Tempo[1].Bpm);
            Equal(3, imported.MeterMap.Meter[1].Signature.Numerator);
            Midi.Export(score, Path.Combine(dir, "part.mid"));
            File.WriteAllText(Path.Combine(dir, "sub", "child.sonqelra"), """
                import midi "../part.mid"
                score "child" {
                 let duration = 2
                 fn make(p: Pitch) -> Music {
                 return note(p, duration)
                 }
                 track "inner" {
                 instrument "Piano"
                 play module("part")."part".track."Melody"
                 }
                 export midi "ignored.mid"
                }
                """);
            var source = """
                import sonqelra "sub/child.sonqelra"
                import musicxml "part.musicxml"
                score "first" {
                 fn make(p: Pitch) -> Music {
                 return note(p, 1)
                 }
                 track "local" {
                 instrument "Piano"
                 play note(C4, 1)
                 }
                }
                score "combined" {
                 import score "first"
                 fn use(p: Pitch) -> Music {
                 return module('child')."child".fn.make(p)
                 }
                 track "new" {
                  instrument "Piano"
                  play use(D4) + score("first").fn.make(E4) + module("part")."Source".track."Melody" + score("first").track."local"
                 }
                 export midi "result.mid"
                }
                """;
            var result = Compiler.CompileSource(source, Path.Combine(dir, "main.sonqelra"));
            Equal(1, result.Scores[1].Score.Tracks.Count);
            var events = result.Scores[1].Score.Tracks[0].Music.IterEvents().ToArray();
            Equal(62, events[0].Pitch.Midi);
            Equal((Rational)2, events[0].Duration);
            Equal(64, events[1].Pitch.Midi);
            Equal(1, result.Exports.Count);
            Equal("result.mid", result.Exports[0].Path);
            var loop = Path.Combine(dir, "loop.sonqelra");
            File.WriteAllText(loop, "import sonqelra \"loop.sonqelra\"");
            var error = Throws<SemanticException>(() => Compiler.CompileSource(File.ReadAllText(loop), loop));
            Equal(1, error.Span.Start.Line);
            if (!error.Message.Contains("Circular import")) throw new Exception("Expected circular import error");
            Throws<SemanticException>(() => Compiler.CompileSource("import midi \"x.mid\""));
            Throws<SemanticException>(() => Compiler.CompileSource("import midi \"missing.mid\"", loop));
            Throws<SemanticException>(() => Compiler.CompileSource("score \"x\" {\n import score \"missing\"\n}"));
        }
        finally { Directory.Delete(dir, true); }
    }),
    ("MIDI and XML roundtrip", () =>
    {
        var dir = Path.Combine(Path.GetTempPath(), "sonqelra-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        try
        {
            var track = new Track(Note.Create("C4", 1) + new Rest(1) + Note.Create("E4", new Rational(1, 2), 100),
                "Piano", "piano", false, [new ControlChange(0, 64, 127), new PitchBend(1, -100)]);
            var score = new Score([track], "Example",
                new TempoMap([(0, new Rational(240, 2)), (2, new Rational(300, 2))]),
                new MeterMap([(0, new TimeSignature(4, 4))]));
            var midi = Path.Combine(dir, "x.mid");
            Midi.Export(score, midi);
            var loaded = Midi.Import(midi);
            Equal("60,64", string.Join(',', loaded.Tracks[0].Music.IterEvents().Select(e => e.Pitch.Midi)));
            Equal(2, loaded.Tracks[0].Controls.Count);
            Equal((Rational)150, loaded.TempoMap.Tempo[1].Bpm);
            var xml = Path.Combine(dir, "x.musicxml");
            MusicXml.Export(score, xml);
            var doc = XDocument.Load(xml);
            Equal("Example", doc.Root!.Element("work")!.Element("work-title")!.Value);
            Equal("C", doc.Descendants("pitch").First().Element("step")!.Value);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }),
    ("Export preflight and override", () =>
    {
        var source = """
                     score "x" {
                      track t {
                       instrument "Piano"
                       play note(C4, 1)
                      }
                      export midi "x.mid"
                      export custom "x.txt"
                     }
                     """;
        var result = Compiler.CompileSource(source);
        var dir = Path.Combine(Path.GetTempPath(), "sonqelra-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        try
        {
            Throws<ExportException>(() => Exports.Execute(result, dir));
            Equal(0, Directory.GetFiles(dir).Length);
            Exports.Execute(result, dir,
                new Dictionary<string, Action<Score, string>>
                    { { "custom", (score, path) => File.WriteAllText(path, score.Title) } });
            Equal("x", File.ReadAllText(Path.Combine(dir, "x.txt")));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }),
    ("Export rejection and time maps", () =>
    {
        var dir = Path.Combine(Path.GetTempPath(), "sonqelra-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        try
        {
            var duplicate =
                Compiler.CompileSource(
                    "score \"x\" {\n track t {\n instrument \"Piano\"\n play note(C4, 1)\n }\n export midi \"x.mid\"\n export midi \"./x.mid\"\n}");
            Throws<ExportException>(() => Exports.Execute(duplicate, dir));
            Equal(0, Directory.GetFiles(dir).Length);
            if (!OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(Path.Combine(dir, "actual"));
                Directory.CreateSymbolicLink(Path.Combine(dir, "alias"), Path.Combine(dir, "actual"));
                var linked =
                    Compiler.CompileSource(
                        "score \"x\" {\n track t {\n instrument \"Piano\"\n play note(C4, 1)\n }\n export midi \"actual/x.mid\"\n export midi \"alias/x.mid\"\n}");
                Throws<ExportException>(() => Exports.Execute(linked, dir));
            }

            var score = new Score([new Track(Note.Create("C4", new Rational(1, 7)), "Piano", "t")], "x");
            Throws<ArgumentException>(() => Midi.Export(score, Path.Combine(dir, "inexact.mid")));
            var overlapping = new Score([new Track(Note.Create("C4", 2) | Note.Create("C4", 1), "Piano", "t")], "x");
            Throws<ArgumentException>(() => Midi.Export(overlapping, Path.Combine(dir, "overlap.mid")));
            var badMeter = new Score([new Track(new Rest(8), "Piano", "t")], "x",
                meterMap: new MeterMap([(0, new TimeSignature(4, 4)), (2, new TimeSignature(3, 4))]));
            Throws<ArgumentException>(() => MusicXml.Export(badMeter, Path.Combine(dir, "bad.xml")));
            Throws<ArgumentException>(() =>
            {
                var tempoMap = new TempoMap([(1, 120)]);
            });
            Throws<ArgumentException>(() =>
            {
                var timeSignature = new TimeSignature(4, 3);
            });
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }),
    ("Import external MIDI polyphony and controls", () =>
    {
        var fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        var score = Midi.Import(Path.Combine(fixtures, "polyphony.mid"));
        Equal(2, score.Tracks.Count);
        Equal("Violin", score.Tracks[0].Instrument);
        Equal("Acoustic Grand Piano", score.Tracks[1].Instrument);
        Equal(3, score.Tracks[0].Music.Duration);
        Equal(new Rational(1, 2), score.Tracks[0].Music.Events()[0].Start);
        Equal(new Rational(3, 2), score.Tracks[1].Music.Events()[0].Duration);
        Equal(100, score.TempoMap.Tempo[0].Bpm);
        Equal(3, score.MeterMap.Meter[0].Signature.Numerator);
        var drums = Midi.Import(Path.Combine(fixtures, "drums.mid"));
        Equal(new Rational(60000000, 500001), drums.TempoMap.Tempo[0].Bpm);
        Equal(true, drums.Tracks[0].IsPercussion);
        Equal(3, drums.Tracks[0].Controls.Count);
        Equal(new PitchBend(new Rational(1, 2), -1024), drums.Tracks[0].Controls[1]);
    }),
    ("MusicXML voices and ties", () =>
    {
        Music part = (new Rest(3) + Note.Create("Db4", 2)) | Note.Create("G4", new Rational(1, 3)) |
                     Note.Create("E4", 1);
        var score = new Score([new Track(part, "Piano", "Keys"), new Track(Note.Create("C5", 1), "Flute", "Flute")],
            "标题", new TempoMap([(0, 120), (new Rational(1, 3), 90)]),
            new MeterMap([(0, new TimeSignature(4, 4)), (4, new TimeSignature(3, 4))]));
        var path = Path.GetTempFileName();
        try
        {
            MusicXml.Export(score, path);
            var root = XDocument.Load(path).Root!;
            Equal(2, root.Elements("part").Count());
            var measures = root.Element("part")!.Elements("measure").ToArray();
            Equal("3", measures[0].Element("attributes")!.Element("divisions")!.Value);
            Equal("1",
                measures[0].Elements("direction").First(d => d.Element("offset") != null).Element("offset")!.Value);
            Equal(true, measures[0].Element("backup") != null);
            Equal("-1",
                measures[0].Elements("note").First(n => n.Element("pitch")?.Element("step")?.Value == "D")
                    .Element("pitch")!.Element("alter")!.Value);
            Equal("start",
                measures[0].Elements("note").First(n => n.Element("tie") != null).Element("tie")!.Attribute("type")!
                    .Value);
            Equal("stop",
                measures[1].Elements("note").First(n => n.Element("tie") != null).Element("tie")!.Attribute("type")!
                    .Value);
            Equal("3", measures[1].Element("attributes")!.Element("time")!.Element("beats")!.Value);
        }
        finally
        {
            File.Delete(path);
        }
    }),
    ("Existing example", () =>
    {
        var result =
            Compiler.CompileSource(
                File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "asdf.sonqelra")));
        Equal(1, result.Scores.Count);
        Equal("E", result.Scores[0].Key!.Root);
        Equal("minor", result.Scores[0].Key!.Mode);
        var lines = new List<string>();
        foreach (var sr in result.Scores)
        {
            lines.Add($"S|{sr.Score.Title}|{sr.Key?.Root}|{sr.Key?.Mode}");
            foreach (var track in sr.Score.Tracks)
            {
                lines.Add($"T|{track.Name}|{track.Instrument}|{track.IsPercussion}|{track.Music.Duration}");
                foreach (var e in track.Music.IterEvents().OrderBy(e => e.Start).ThenBy(e => e.Pitch.Midi)
                             .ThenBy(e => e.Duration)
                             .ThenBy(e => e.Velocity))
                    lines.Add($"E|{e.Start}|{e.Duration}|{e.Pitch.Midi}|{e.Velocity}");
            }
        }

        Equal(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "asdf.expected")).Replace("\r\n", "\n"),
            string.Join('\n', lines) + "\n");
    })
};
int failures = 0;
foreach (var (name, test) in tests)
{
    try
    {
        test();
        Console.WriteLine($"PASS {name}");
    }
    catch (Exception ex)
    {
        failures++;
        Console.Error.WriteLine($"FAIL {name}: {ex}");
    }
}

return failures == 0 ? 0 : 1;

static List<(int High, int Channel, int A, int B)> ReadMidiEvents(string path)
{
    var data = File.ReadAllBytes(path);
    var offset = 0;
    int Byte() => data[offset++];
    int Big(int count)
    {
        var value = 0;
        for (var index = 0; index < count; index++) value = (value << 8) | Byte();
        return value;
    }
    long Variable()
    {
        long value = 0;
        while (true)
        {
            var current = Byte();
            value = (value << 7) | (long)(current & 127);
            if ((current & 128) == 0) return value;
        }
    }
    if (System.Text.Encoding.ASCII.GetString(data, 0, 4) != "MThd") throw new Exception("Invalid MIDI header");
    offset = 4;
    var headerLength = Big(4);
    Big(2);
    var tracks = Big(2);
    Big(2);
    offset += headerLength - 6;
    var events = new List<(int, int, int, int)>();
    for (var track = 0; track < tracks; track++)
    {
        if (System.Text.Encoding.ASCII.GetString(data, offset, 4) != "MTrk") throw new Exception("Invalid MIDI track");
        offset += 4;
        var length = Big(4);
        var end = offset + length;
        var running = 0;
        while (offset < end)
        {
            Variable();
            var status = data[offset] < 0x80 ? running : Byte();
            running = status;
            if (status == 0xFF)
            {
                Byte();
                var metaLength = checked((int)Variable());
                offset += metaLength;
                continue;
            }
            if (status is 0xF0 or 0xF7)
            {
                var sysexLength = checked((int)Variable());
                offset += sysexLength;
                continue;
            }
            var high = status & 0xF0;
            var channel = status & 0x0F;
            var first = Byte();
            var second = high is 0xC0 or 0xD0 ? 0 : Byte();
            events.Add((high, channel, first, second));
        }
        if (offset != end) throw new Exception("Invalid MIDI track length");
    }
    return events;
}

static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new Exception($"Expected {expected}, got {actual}");
}

static T Throws<T>(Action action) where T : Exception
{
    try
    {
        action();
    }
    catch (T e)
    {
        return e;
    }

    throw new Exception($"Expected {typeof(T).Name}");
}

sealed class CountingMusic : Music
{
    public int Enumerations { get; private set; }
    public override Rational Duration => 1;

    public override IEnumerable<Event> IterEvents()
    {
        Enumerations++;
        yield return new Event(0, 1, Pitch.Parse("C4"));
    }
}

sealed class InfiniteMusic : Music
{
    public override Rational Duration => 1;

    public override IEnumerable<Event> IterEvents()
    {
        while (true) yield return new Event(0, 1, Pitch.Parse("C4"));
    }
}

sealed class OutOfOrderMusic : Music
{
    public override Rational Duration => 4;
    public override IEnumerable<Event> IterEvents()
    {
        yield return new Event(2, 1, Pitch.Parse("E4"));
        yield return new Event(0, 1, Pitch.Parse("E4"));
    }
}
