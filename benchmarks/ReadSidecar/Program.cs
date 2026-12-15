using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using ReadSidecar;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

return args switch
{
    ["run", .. var rest] => Runner.Run(rest),
    ["worker", .. var rest] => Worker.Run(rest),
    ["build", .. var rest] => BuilderRole.Run(rest),
    _ => throw new ArgumentException(
        "usage: run <outputDir> [--smoke] | worker <op> <mode> <store> <sidecar> <expected> | build <store> <sidecar> <generation>"),
};

namespace ReadSidecar
{
    static class Util
    {
        /// <summary>Runs the same assembly in a fresh process and returns its stdout.</summary>
        public static string Child(params string[] arguments)
        {
            string executable = Environment.ProcessPath ?? throw new InvalidOperationException("No process path.");
            var info = new ProcessStartInfo { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            {
                info.FileName = executable;
                info.ArgumentList.Add(typeof(Util).Assembly.Location);
            }
            else info.FileName = executable;
            foreach (string argument in arguments) info.ArgumentList.Add(argument);
            using var process = Process.Start(info) ?? throw new IOException("Failed to start child process.");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            process.WaitForExit();
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Child failed ({process.ExitCode}): {stderr.Result}{Environment.NewLine}{stdout.Result}");
            return stdout.Result.Trim();
        }

        public static T Parse<T>(string stdout) where T : class
        {
            string line = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)[^1].Trim();
            return JsonSerializer.Deserialize<T>(line) ?? throw new InvalidDataException("Invalid child output.");
        }

        public static double Median(IEnumerable<double> values)
        {
            double[] sorted = [.. values.OrderBy(v => v)];
            return sorted.Length == 0 ? 0 : sorted.Length % 2 == 1
                ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
        }

        public static void WriteCsv(string path, string[] header, IEnumerable<object?[]> rows)
        {
            var text = new StringBuilder();
            text.Append(string.Join(',', header.Select(Quote))).Append('\n');
            foreach (var row in rows) text.Append(string.Join(',', row.Select(Quote))).Append('\n');
            File.WriteAllText(path, text.ToString(), new UTF8Encoding(false));
        }

        private static string Quote(object? value)
        {
            string text = value switch
            {
                null => "",
                bool flag => flag ? "True" : "False",
                double number => number.ToString("0.####", CultureInfo.InvariantCulture),
                IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
                _ => value.ToString() ?? ""
            };
            return text.Contains(',') || text.Contains('"') || text.Contains('\n')
                ? "\"" + text.Replace("\"", "\"\"") + "\"" : text;
        }

        public static double Round(double value) => Math.Round(value, 4);
    }

    static class RowText
    {
        /// <summary>Exact comparison text. FileId is the only field the sidecar does not store.</summary>
        public static string Of(Row row) => JsonSerializer.Serialize(row with { Entry = row.Entry with { FileId = null } });
    }
}
