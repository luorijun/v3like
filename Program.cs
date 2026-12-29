#if DEBUG
if (args.Length > 0) {
    const int DefaultBuildFrequency = 1432;
    try {
        if (args[0] == "--build-surface" && args.Length is 2 or 3) {
            var frequency = args.Length == 3 ? ParseFrequency(args[2]) : DefaultBuildFrequency;
            await monogame.Asset.SurfaceWriter.Write(args[1], frequency);
        }
        else if (args[0] == "--build-terrain" && args.Length is 2 or 3 or 4) {
            string maskSource = null;
            var frequency = DefaultBuildFrequency;
            if (args.Length == 3) {
                if (int.TryParse(args[2], System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out var parsed)) {
                    if (parsed < 2) {
                        throw new System.ArgumentOutOfRangeException(nameof(args), $"Invalid frequency '{args[2]}'; expected integer >= 2.");
                    }
                    frequency = parsed;
                }
                else {
                    maskSource = args[2];
                }
            }
            else if (args.Length == 4) {
                maskSource = args[2];
                frequency = ParseFrequency(args[3]);
            }
            await monogame.Asset.TerrainWriter.Write(args[1], maskSource, frequency);
        }
        else {
            PrintUsage();
            System.Environment.ExitCode = 1;
        }
    }
    catch (System.Exception error) {
        System.Console.Error.WriteLine(error.Message);
        System.Environment.ExitCode = 1;
    }
    return;

    static int ParseFrequency(string text) {
        if (!int.TryParse(text, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var value) || value < 2) {
            throw new System.ArgumentOutOfRangeException(nameof(text), $"Invalid frequency '{text}'; expected integer >= 2.");
        }
        return value;
    }

    static void PrintUsage() {
        System.Console.Error.WriteLine("Usage:");
        System.Console.Error.WriteLine("  dotnet run -c Debug -- --build-surface <mask.nc> [frequency]");
        System.Console.Error.WriteLine("  dotnet run -c Debug -- --build-terrain <relief.nc> [mask.nc] [frequency]");
    }
}
#endif

using var game = new monogame.GameApp();
game.Run();
