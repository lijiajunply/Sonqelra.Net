# Sonqelra for .NET

C# implementation of the Sonqelra music model, language, and MIDI/MusicXML backends. Requires .NET 10.

```sh
dotnet build Sonqelra.slnx
dotnet run --project Sonqelra.Tests
dotnet run --project Sonqelra.ConsoleApp -- path/to/piece.sonqelra
```

The CLI resolves relative export paths against the source file directory. Compilation alone performs no file writes.

```csharp
using Sonqelra.Lang;
using Sonqelra.Backends;

var result = Compiler.CompileSource(source, "piece.sonqelra");
var score = result.Scores[0].Score;
Exports.Execute(result, baseDirectory);
Midi.Import("input.mid");
MusicXml.Import("input.musicxml");
MusicXml.Export(score, "output.musicxml");
```

Times are exact `Rational` values in quarter notes. `Music.IterEvents()` enumerates events lazily. Custom export formats can be registered (or built-in formats overridden) by passing a dictionary of `Action<Score, string>` to `Exports.Execute`.

The MIDI backend supports type 0 and 1 files with quarter-note time division; export uses 480 ticks per quarter note and rejects timing it cannot represent exactly. MusicXML meter changes must occur at measure boundaries. Exporting multiple files is not transactional.

## Import syntax

Import files at the top level, then select a function or track where needed:

```sonqelra
import sonqelra "parts/guitar.sonqelra"
import midi "melody.mid"

score "Combined" {
    track "Guitar" {
        instrument "Distortion Guitar"
        play module("guitar")."Electric Road".fn.power_chord(E3, B3)
    }
    track "Melody" {
        instrument "Piano"
        play module("melody")."melody".track."Original track name"
    }
}
```

Module names are filenames without extensions. Scores and tracks are selected by their original names. MIDI uses the filename as its score title; MusicXML uses its title or the filename if absent. MIDI and MusicXML contain no Sonqelra functions. Selecting a track returns its `Music`, without its instrument or controls; specify the instrument on the destination track.

A later score can declare `import score "Title"` and use `score("Title").fn.function(...)` or `score("Title").track."Track"` to access an earlier score in the same file. Imports register references and never automatically add tracks. Script functions retain their declaration closures. Files are read at compile time, but imported export plans are not executed. Relative paths are resolved against the source file containing the import; pass `filename` to `Compiler.CompileSource` for relative imports. Nested imports are supported, cycles and duplicate module or score names are rejected.

MusicXML import accepts uncompressed `score-partwise` documents, including pitched notes, rests, chords, multiple voices, ties and MIDI instruments. Note velocity defaults to 80. Grace notes, microtones and unpitched percussion notes are unsupported; repeat markings, lyrics and other notation are not converted.

### Guitar tablature

`dotnet run --project examples/GuitarPolyphonic` writes a multi-voice TAB MusicXML file.
The polyphonic DSL example can be run with `dotnet run --project Sonqelra.ConsoleApp -- examples/guitar_polyphonic.sonqelra`.
Standard, `drop_d` and custom six-string tunings, full capo, chords, sustained voices,
automatic placement and explicit string/fret constraints are supported. The custom list
is always in physical string order 1–6, for example `tuning [E4, B3, G3, D3, A2, D2]`.
`examples/guitar_drop_d_capo.sonqelra` demonstrates capo and combined staves. In DSL,
`tab(note(E4, 1), string: 2, fret: 5)` fixes a position;
`tab(music, min_fret: 5, max_fret: 7)` constrains a fragment's fret range. Track settings can
also provide a hard fret range and soft `preferred_fret`, `prefer_open` and `shift_cost` preferences.

`GuitarArranger.Arrange` returns an arrangement with `Optimal` and diagnostics;
`PolyphonicGuitarArranger.Arrange` additionally exposes search status and budget statistics.
`MusicXml.Export(score, path, arrangements)` validates snapshots before reusing them.
The MusicXML importer preserves supported explicit string/fret markings, including uniquely
matched tied fragments, complete six-string tunings and capo. Alternate TAB staves are paired
with their standard staff, and ambiguous associations are rejected. Target tracks still supply
their own settings; use `retab(music)` in DSL or `new UnconstrainedMusic(music)` in C# to
explicitly discard internal fingering constraints before reassigning them.

`display tab`, `display standard` and `display standard_and_tab` select the staff mode.
Sonqelra's checked MusicXML metadata preserves partial-bar track lengths and guitar settings,
including for standard-only notation; incompatible staff or timeline edits are reported as conflicts.
The optional MuseScore 4.7.8 adapter renders PDF or SVG without making MuseScore a core dependency:

```sh
dotnet run --project Sonqelra.ConsoleApp -- render input.musicxml output.pdf --tool /path/to/mscore
```

The adapter uses a temporary copy to compensate for MuseScore's capo display and cue sizing;
directly opening original MusicXML in MuseScore may show physical instead of capo-relative frets.
Other software may interpret alternate staves differently. Shared `phase1.json` (contract 2),
`phase2.json` (contract 9), `phase3.json` (contract 3) and duration fixtures are copied from the
Python repository's `tests/fixtures/tablature/` directory. Performance and visual acceptance
details are maintained in its `docs/tablature-acceptance/README.md`.
