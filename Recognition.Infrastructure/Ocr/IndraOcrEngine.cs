using System.Diagnostics;
using System.Drawing.Imaging;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Recognition.Core;

namespace Recognition.Infrastructure;

internal sealed class IndraOcrEngine : IOcrEngine
{
    internal const string ThreadsKey = "Threads";
    internal const string JapaneseOnlyKey = "JapaneseOnly";
    private const string PackageSpec = "indra-ocr==1.2.0";
    private const string WorkerScriptName = "indra_worker.py";
    private static readonly object BootstrapLock = new();
    private static readonly Dictionary<string, SharedWorker> Workers = [];
    private static string? pythonExecutablePath;
    private static string? workerScriptPath;
    private readonly SharedWorker worker;

    public IndraOcrEngine(IReadOnlyDictionary<string, string> parameters)
    {
        var threads = ReadThreads(parameters);
        var japaneseOnly = ReadJapaneseOnly(parameters);
        var bootstrap = EnsureBootstrap();
        var key = $"{threads}|{japaneseOnly}";
        lock (BootstrapLock)
        {
            if (!Workers.TryGetValue(key, out var existing) || existing.Process.HasExited)
            {
                existing = new SharedWorker(bootstrap.PythonExecutablePath, bootstrap.WorkerScriptPath, threads, japaneseOnly);
                Workers[key] = existing;
            }

            worker = existing;
        }
    }

    public OcrResult Read(RecognitionFrame frame)
    {
        lock (worker.ProcessLock)
        {
            if (worker.Process.HasExited)
            {
                throw new InvalidOperationException(BuildWorkerFailureMessage(worker, "Indra OCR worker exited unexpectedly."));
            }

            var imagePath = Path.Combine(worker.TempDirectory, $"{Guid.NewGuid():N}.png");
            using (var bitmap = OpenCvFrameConversion.ToBitmap(frame))
            {
                bitmap.Save(imagePath, ImageFormat.Png);
            }

            try
            {
                worker.Process.StandardInput.WriteLine(imagePath);
                worker.Process.StandardInput.Flush();
                var responseLine = worker.Process.StandardOutput.ReadLine();
                if (string.IsNullOrWhiteSpace(responseLine))
                {
                    throw new InvalidOperationException(BuildWorkerFailureMessage(worker, "Indra OCR worker returned no result."));
                }

                return ParseResponse(responseLine);
            }
            finally
            {
                if (File.Exists(imagePath))
                {
                    File.Delete(imagePath);
                }
            }
        }
    }

    public void Dispose()
    {
    }

    internal static int ReadThreads(IReadOnlyDictionary<string, string> parameters)
    {
        return parameters.TryGetValue(ThreadsKey, out var raw)
            && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            && value is >= 1 and <= 64
                ? value
                : 4;
    }

    internal static bool ReadJapaneseOnly(IReadOnlyDictionary<string, string> parameters)
    {
        return !parameters.TryGetValue(JapaneseOnlyKey, out var raw) || !bool.TryParse(raw, out var value) || value;
    }

    internal static OcrResult ParseResponse(string responseLine)
    {
        using var json = JsonDocument.Parse(responseLine);
        var root = json.RootElement;
        if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
        {
            throw new InvalidOperationException(error.GetString() ?? "Indra OCR worker failed.");
        }

        var blocks = new List<OcrTextBlock>();
        if (root.TryGetProperty("lines", out var lines) && lines.ValueKind == JsonValueKind.Array)
        {
            foreach (var line in lines.EnumerateArray())
            {
                var text = line.TryGetProperty("text", out var t) ? (t.GetString() ?? string.Empty).Trim() : string.Empty;
                if (text.Length == 0)
                {
                    continue;
                }

                var confidence = line.TryGetProperty("conf", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetDouble() : 0d;
                blocks.Add(new OcrTextBlock(text, confidence));
            }
        }

        var all = string.Join(Environment.NewLine, blocks.Select(b => b.Text));
        var average = blocks.Count == 0 ? 0d : blocks.Average(b => b.Confidence);
        return new OcrResult(all, average, blocks);
    }

    private static (string PythonExecutablePath, string WorkerScriptPath) EnsureBootstrap()
    {
        lock (BootstrapLock)
        {
            if (!string.IsNullOrWhiteSpace(pythonExecutablePath) && !string.IsNullOrWhiteSpace(workerScriptPath))
            {
                return (pythonExecutablePath, workerScriptPath);
            }

            var root = Path.Combine(AppContext.BaseDirectory, "IndraOcr");
            var venvDirectory = Path.Combine(root, "venv");
            var pythonPath = Path.Combine(venvDirectory, "Scripts", "python.exe");
            var scriptPath = Path.Combine(root, WorkerScriptName);
            var marker = Path.Combine(venvDirectory, "installed.txt");
            Directory.CreateDirectory(root);

            if (!File.Exists(pythonPath))
            {
                RunProcess("python", $"-m venv \"{venvDirectory}\"", root, "Failed to create Python virtual environment for Indra OCR.");
            }

            if (!File.Exists(marker) || File.ReadAllText(marker).Trim() != PackageSpec)
            {
                RunProcess(pythonPath, "-m pip install --upgrade pip", root, "Failed to update pip for Indra OCR.");
                RunProcess(pythonPath, $"-m pip install {PackageSpec}", root, "Failed to install Indra OCR.");
                File.WriteAllText(marker, PackageSpec);
            }

            File.WriteAllText(scriptPath, WorkerScript, new UTF8Encoding(false));
            pythonExecutablePath = pythonPath;
            workerScriptPath = scriptPath;
            return (pythonExecutablePath, workerScriptPath);
        }
    }

    private static string BuildWorkerFailureMessage(SharedWorker worker, string message)
    {
        lock (worker.ErrorBuffer)
        {
            var details = worker.ErrorBuffer.ToString().Trim();
            return string.IsNullOrWhiteSpace(details) ? message : $"{message}{Environment.NewLine}{details}";
        }
    }

    private static void RunProcess(string fileName, string arguments, string workingDirectory, string failureMessage)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        process.Start();
        var stderrTask = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = stderrTask.GetAwaiter().GetResult();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"{failureMessage}{Environment.NewLine}Command: {fileName} {arguments}{Environment.NewLine}{stdout}{Environment.NewLine}{stderr}".Trim());
        }
    }

    // Indra OCR の行ごとの文字種の判定はカタカナを別の文字種と取り違えるため、日本語に固定するときは
    // すべての行を日本語・中国語の読み取り器（英数字も読める）へ回す。
    private const string WorkerScript =
"""
import json
import sys
from pathlib import Path

sys.stdout.reconfigure(encoding="utf-8")
threads = int(sys.argv[1])
japanese_only = sys.argv[2] == "1"

import indra_ocr

converter = indra_ocr.load(threads=threads, math=False, mode="ocr")
if japanese_only:
    engine = next(v for v in vars(converter).values() if hasattr(v, "line_groups"))
    engine.line_groups = lambda crops, batch=64: (["cjk"] * len(crops), [True] * len(crops))

for raw in sys.stdin:
    image_path = raw.strip()
    if not image_path:
        continue
    if image_path == "__quit__":
        break
    try:
        lines = []
        for _, page in converter.convert(Path(image_path)):
            for line in page.lines:
                lines.append({"text": line.text or "", "conf": float(line.conf or 0.0)})
        print(json.dumps({"lines": lines}, ensure_ascii=False), flush=True)
    except Exception as ex:
        print(json.dumps({"error": str(ex)}, ensure_ascii=False), flush=True)
""";

    private sealed class SharedWorker
    {
        public SharedWorker(string pythonExecutablePath, string workerScriptPath, int threads, bool japaneseOnly)
        {
            TempDirectory = Path.Combine(Path.GetTempPath(), "GenericRecognitionWorkbench", "indra-ocr");
            Directory.CreateDirectory(TempDirectory);
            Process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = pythonExecutablePath,
                    Arguments = $"\"{workerScriptPath}\" {threads.ToString(CultureInfo.InvariantCulture)} {(japaneseOnly ? "1" : "0")}",
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardInputEncoding = new UTF8Encoding(false),
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            Process.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    lock (ErrorBuffer)
                    {
                        ErrorBuffer.AppendLine(e.Data);
                    }
                }
            };
            Process.Start();
            Process.BeginErrorReadLine();
        }

        public object ProcessLock { get; } = new();

        public StringBuilder ErrorBuffer { get; } = new();

        public Process Process { get; }

        public string TempDirectory { get; }
    }
}
