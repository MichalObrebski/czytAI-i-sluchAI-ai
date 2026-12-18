using System.IO;

namespace CzytAI.AgentApp.Configuration;

/// <summary>
/// Loads API keys and optional settings from a <c>.env</c> file (KEY=VALUE per line) into the
/// process environment. Variables already set in the system take precedence over file values.
/// </summary>
public static class SecretsLoader {
    private const string FileName = ".env";

    public static void Load() {
        string? path = FindEnvFile();
        if (path is null) {
            return;
        }

        foreach (string rawLine in File.ReadAllLines(path)) {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) {
                continue;
            }

            int separator = line.IndexOf('=');
            if (separator <= 0) {
                continue;
            }

            string key = line[..separator].Trim();
            string value = line[(separator + 1)..].Trim().Trim('"', '\'');

            if (value.Length > 0 && string.IsNullOrEmpty(Environment.GetEnvironmentVariable(key))) {
                Environment.SetEnvironmentVariable(key, value);
            }
        }
    }

    private static string? FindEnvFile() {
        string baseDirPath = Path.Combine(AppContext.BaseDirectory, FileName);
        if (File.Exists(baseDirPath)) {
            return baseDirPath;
        }

        string cwdPath = Path.Combine(Directory.GetCurrentDirectory(), FileName);
        if (File.Exists(cwdPath)) {
            return cwdPath;
        }

        // Walk up from bin/<Config>/<TFM> to project dir and repository root so a .env placed
        // in src/CzytAI.AgentApp/.env or repo root works without manual copying.
        DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory).Parent;
        for (int depth = 0; depth < 6 && dir is not null; depth++, dir = dir.Parent) {
            string candidate = Path.Combine(dir.FullName, FileName);
            if (File.Exists(candidate)) {
                return candidate;
            }
        }

        return null;
    }
}
