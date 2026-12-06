using Sonqelra.Core;
using Sonqelra.Tablature;
using Sonqelra.Backends;

Music bass = new ConstrainedMusic(Note.Create("E2", 4), 6, 0);
Music phrase = new ConstrainedMusic(Note.Create("E4", 1) + Note.Create("F4", 1), 2, minFret: 5, maxFret: 6);
var settings = new TablatureSettings(preferredFret: 5);
var score = new Score([new Track(bass | phrase.Repeat(2), "Acoustic Guitar (steel)", "Guitar", tablature: settings)], "Guitar polyphony");
var result = PolyphonicGuitarArranger.Arrange(score, maxExpansions: 100000, maxStates: 200);
if (result.Arrangement is null) throw new InvalidOperationException($"Guitar search did not produce a solution: {result.Status}");
Console.WriteLine($"Optimal: {result.Optimal}; expansions: {result.Expansions}");
MusicXml.Export(score, "guitar-polyphonic.musicxml", new Dictionary<int, TabArrangement> { [0] = result.Arrangement });
