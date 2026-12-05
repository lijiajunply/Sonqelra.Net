using Sonqelra.Core;
using Sonqelra.Tablature;
using Sonqelra.Backends;

Music melody = Note.Create("E4", 1) + Note.Create("F#4", 1) + Note.Create("G4", 1)
               + new Rest(1) + Note.Create("E4", 2);
var settings = new TablatureSettings(GuitarConfig.Standard(frets: 22));
var score = new Score([new Track(melody, "Acoustic Guitar (steel)", "Guitar", tablature: settings)], "Guitar Study");
var arrangement = GuitarArranger.Arrange(score);
MusicXml.Export(score, "guitar.musicxml", new Dictionary<int, TabArrangement> { [0] = arrangement });
