using System.IO;

namespace czytAI_i_sluchAI_ai.Infrastructure.Configuration
{
    /// <summary>
    /// Loads API keys from a <c>.env</c> file (KEY=VALUE per line) into the process environment.
    /// Variables already set in the system take precedence over values from the file.
    /// </summary>
    public static class SecretsLoader
    {
        public const string FileName = ".env";

        public static void Load()
        {
            var path = Path.Combine(AppContext.BaseDirectory, FileName);
            if (!File.Exists(path))
            {
                return;
            }

            foreach (var rawLine in File.ReadAllLines(path))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith('#'))
                {
                    continue;
                }

                var separator = line.IndexOf('=');
                if (separator <= 0)
                {
                    continue;
                }

                var key = line[..separator].Trim();
                var value = line[(separator + 1)..].Trim().Trim('"', '\'');

                if (value.Length > 0 && string.IsNullOrEmpty(Environment.GetEnvironmentVariable(key)))
                {
                    Environment.SetEnvironmentVariable(key, value);
                }
            }
        }
    }
}
