using Sonqelra.Lang;
using Sonqelra.Backends;
using System.Text;

if (args.Length > 0 && args[0] == "inspect")
{
    string? sourcePath = null;
    string? musicxmlPath = null;
    for (var i = 1; i < args.Length; i++)
    {
        if (args[i] == "--musicxml" && i + 1 < args.Length) musicxmlPath = args[++i];
        else if (sourcePath is null && !args[i].StartsWith("--", StringComparison.Ordinal)) sourcePath = args[i];
        else
        {
            Console.Error.WriteLine("Usage: sonqelra inspect <source.sonqelra> [--musicxml output.musicxml]");
            return 1;
        }
    }

    if (sourcePath is null)
    {
        Console.Error.WriteLine("Usage: sonqelra inspect <source.sonqelra> [--musicxml output.musicxml]");
        return 1;
    }

    try
    {
        var path = Path.GetFullPath(sourcePath);
        var source = File.ReadAllText(path, new UTF8Encoding(false, true));
        Console.WriteLine(Inspect.InspectSource(source, path, musicxmlPath));
        return 0;
    }
    catch (Exception ex) when (ex is SonqelraException or IOException or UnauthorizedAccessException
                                   or DecoderFallbackException or ArgumentException)
    {
        Console.WriteLine(Inspect.ErrorJson(ex, sourcePath));
        return 1;
    }
}

if (args.Length > 0 && args[0] == "render")
{
    if (args.Length < 3 || (args.Length - 3) % 2 != 0)
    {
        Console.Error.WriteLine("Usage: sonqelra render <input.musicxml> <output.pdf|svg> [--tool path] [--timeout seconds]");
        return 1;
    }
    try
    {
        var tool = "mscore"; var timeout = 60;
        for (var i = 3; i < args.Length; i += 2)
        {
            if (args[i] == "--tool") tool = args[i + 1];
            else if (args[i] == "--timeout" && int.TryParse(args[i + 1], out var parsed)) timeout = parsed;
            else throw new ArgumentException($"Invalid render option: {args[i]}");
        }
        var rendered = Engraving.RenderMusicXml(args[1], args[2], tool, timeout);
        foreach (var output in rendered.Outputs) Console.WriteLine(output);
        return 0;
    }
    catch (Exception ex) when (ex is EngravingException or IOException or UnauthorizedAccessException or ArgumentException)
    {
        Console.Error.WriteLine(ex.Message);
        if (ex is EngravingException { Stderr.Length: > 0 } error) Console.Error.WriteLine(error.Stderr);
        return 1;
    }
}

if (args.Length != 1)
{
    Console.Error.WriteLine("Usage: sonqelra <source.sonqelra>");
    return 1;
}
try
{
    var path = Path.GetFullPath(args[0]);
    var source = File.ReadAllText(path, new UTF8Encoding(false, true));
    var result = Compiler.CompileSource(source, path);
    Exports.Execute(result, Path.GetDirectoryName(path)!);
    return 0;
}
catch (Exception ex) when (ex is SonqelraException or IOException or UnauthorizedAccessException or DecoderFallbackException or ArgumentException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
