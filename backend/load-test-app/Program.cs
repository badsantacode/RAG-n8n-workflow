using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace LoadTestApp
{
    internal static class Program
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        private static async Task<int> Main(string[] args)
        {
            try { Console.OutputEncoding = Encoding.UTF8; } catch { /* консоль может не поддерживать смену кодировки */ }

            LoadTestConfig config;
            try
            {
                config = LoadConfig();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Ошибка чтения appsettings.json: {ex.Message}");
                return 1;
            }

            string questionsPath;
            try
            {
                questionsPath = ResolveQuestionsPath(config.QuestionsFile);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }

            string[] questions = File.ReadAllLines(questionsPath)
                .Select(l => l.Trim())
                .Where(l => l.Length > 0)
                .ToArray();
            if (questions.Length == 0)
            {
                Console.Error.WriteLine($"Файл вопросов пуст: {questionsPath}");
                return 1;
            }

            string logFolder = CreateLogFolder(Directory.GetCurrentDirectory(), config.DurationMinutes, DateTime.Now);
            using var log = new RunLogger(logFolder, "load-test.log");
            File.WriteAllText(Path.Combine(logFolder, "questions-sent.txt"), File.ReadAllText(questionsPath));

            log.Line($"Нагрузочный тест RAG-чата: {DateTime.Now:dd.MM.yyyy HH:mm:ss}");
            log.Line($"URL: {config.ChatUrl}");
            log.Line($"Вопросов в файле: {questions.Length} ({questionsPath})");
            log.Line($"Желаемая длительность: {config.DurationMinutes} мин (новые запросы после неё не запускаются, текущий поток доводится до конца) | потоков (concurrency): {config.Concurrency} | таймаут запроса: {config.RequestTimeoutSeconds} с");
            log.Line($"Папка логов: {logFolder}");
            log.Line(new string('-', 120));

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(config.RequestTimeoutSeconds) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("LoadTestApp/1.0");

            var results = new ConcurrentBag<RequestResult>();
            int counter = -1;
            TimeSpan testDuration = TimeSpan.FromMinutes(config.DurationMinutes);
            var runWatch = Stopwatch.StartNew();
            object startGate = new();

            var workers = new List<Task>();
            for (int w = 0; w < config.Concurrency; w++)
            {
                workers.Add(Task.Run(async () =>
                {
                    // Новые запросы запускаем только пока не истекло желаемое время теста;
                    // уже начатый поток доводится до конца, даже если время вышло.
                    while (runWatch.Elapsed < testDuration)
                    {
                        int n;
                        lock (startGate)
                        {
                            if (runWatch.Elapsed >= testDuration)
                            {
                                break;
                            }
                            n = Interlocked.Increment(ref counter);
                        }
                        string question = questions[n % questions.Length];
                        RequestResult result = await SendRequestAsync(http, config, n + 1, question);
                        results.Add(result);
                        log.Line(FormatResultLine(result));
                    }
                }));
            }

            await Task.WhenAll(workers);
            runWatch.Stop();

            PrintReport(log, config, results.OrderBy(r => r.Number).ToList(), runWatch.Elapsed);
            log.Line($"Файлы прогона: {logFolder} (load-test.log, questions-sent.txt)");

            int errors = results.Count(r => r.Status == "ERROR");
            return errors == 0 ? 0 : 1;
        }

        private static async Task<RequestResult> SendRequestAsync(HttpClient http, LoadTestConfig config, int number, string question)
        {
            var result = new RequestResult { Number = number, Question = question };
            string sessionId = "loadtest-" + Guid.NewGuid().ToString("N").Substring(0, 12);
            string payload = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["action"] = "sendMessage",
                ["sessionId"] = sessionId,
                ["chatInput"] = question
            });

            var watch = Stopwatch.StartNew();
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, config.ChatUrl)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, CancellationToken.None);
                if (!response.IsSuccessStatusCode)
                {
                    result.Status = "ERROR";
                    result.Error = $"HTTP {(int)response.StatusCode}";
                    result.DurationMs = watch.Elapsed.TotalMilliseconds;
                    return result;
                }

                await using Stream stream = await response.Content.ReadAsStreamAsync(CancellationToken.None);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var answer = new StringBuilder();
                double firstChunkMs = -1;
                bool sawEnd = false;

                while (true)
                {
                    string? line = await reader.ReadLineAsync(CancellationToken.None);
                    if (line == null)
                    {
                        break;
                    }
                    if (line.Length == 0)
                    {
                        continue;
                    }

                    string? type = null;
                    string? content = null;
                    try
                    {
                        using JsonDocument doc = JsonDocument.Parse(line);
                        if (doc.RootElement.ValueKind == JsonValueKind.Object)
                        {
                            if (doc.RootElement.TryGetProperty("type", out JsonElement typeElement) && typeElement.ValueKind == JsonValueKind.String)
                            {
                                type = typeElement.GetString();
                            }
                            if (doc.RootElement.TryGetProperty("content", out JsonElement contentElement) && contentElement.ValueKind == JsonValueKind.String)
                            {
                                content = contentElement.GetString();
                            }
                        }
                    }
                    catch (JsonException)
                    {
                        continue; // не-JSON строка (например, keep-alive) — пропускаем
                    }

                    if (type == "item" && content != null)
                    {
                        if (firstChunkMs < 0)
                        {
                            firstChunkMs = watch.Elapsed.TotalMilliseconds;
                        }
                        result.Chunks++;
                        result.Chars += content.Length;
                        answer.Append(content);
                    }
                    else if (type == "end")
                    {
                        sawEnd = true;
                        break;
                    }
                }

                result.DurationMs = watch.Elapsed.TotalMilliseconds;
                result.TtftMs = firstChunkMs >= 0 ? firstChunkMs : result.DurationMs;
                if (result.Chars == 0)
                {
                    result.Status = "ERROR";
                    result.Error = sawEnd ? "пустой ответ" : "поток оборван без end и без текста";
                }
                else
                {
                    result.Status = "OK";
                }
            }
            catch (OperationCanceledException)
            {
                result.DurationMs = watch.Elapsed.TotalMilliseconds;
                result.Status = "ERROR";
                result.Error = $"таймаут {config.RequestTimeoutSeconds} с";
            }
            catch (HttpRequestException ex)
            {
                result.DurationMs = watch.Elapsed.TotalMilliseconds;
                result.Status = "ERROR";
                result.Error = ex.Message;
            }

            return result;
        }

        private static string FormatResultLine(RequestResult r)
        {
            string seconds = (r.DurationMs / 1000.0).ToString("0.0", Inv);
            string ttft = (r.TtftMs / 1000.0).ToString("0.0", Inv);
            string question = r.Question.Length > 60 ? r.Question.Substring(0, 60) + "…" : r.Question;
            string tail = r.Status == "OK"
                ? $"ttft {ttft,5}s  chars {r.Chars,5}  chunks {r.Chunks,5}"
                : $"{r.Error}";
            return $"#{r.Number,-3} {r.Status,-9} {seconds,6}s  {tail}  | {question}";
        }

        private static void PrintReport(RunLogger log, LoadTestConfig config, List<RequestResult> all, TimeSpan elapsed)
        {
            List<RequestResult> ok = all.Where(r => r.Status == "OK").ToList();
            int errorCount = all.Count(r => r.Status == "ERROR");
            double elapsedSeconds = elapsed.TotalSeconds;

            log.Line(new string('-', 120));
            log.Line("================ ОТЧЁТ О ПРОИЗВОДИТЕЛЬНОСТИ ================");
            log.Line($"Фактическая длительность прогона: {elapsedSeconds.ToString("0.0", Inv)} с (желаемая: {config.DurationMinutes * 60} с, последний поток доведён до конца) | потоков: {config.Concurrency}");
            log.Line($"Запросов отправлено: {all.Count} | успешно: {ok.Count} | ошибок: {errorCount}");

            double rps = ok.Count / elapsedSeconds;
            log.Line($"1) RPS (успешных запросов/с): {rps.ToString("0.000", Inv)}  (запросов/мин: {(rps * 60).ToString("0.00", Inv)})");

            if (ok.Count > 0)
            {
                List<double> durations = ok.Select(r => r.DurationMs / 1000.0).ToList();
                log.Line($"2) Длительность запроса, с: avg {durations.Average().ToString("0.0", Inv)} | p50 {Percentile(durations, 50).ToString("0.0", Inv)} | p95 {Percentile(durations, 95).ToString("0.0", Inv)} | max {durations.Max().ToString("0.0", Inv)}");

                List<double> ttfts = ok.Select(r => r.TtftMs / 1000.0).ToList();
                log.Line($"3) TTFT (до первого чанка), с: avg {ttfts.Average().ToString("0.0", Inv)} | p50 {Percentile(ttfts, 50).ToString("0.0", Inv)} | p95 {Percentile(ttfts, 95).ToString("0.0", Inv)} | max {ttfts.Max().ToString("0.0", Inv)}");

                List<double> genSpeeds = ok.Where(r => r.DurationMs > r.TtftMs)
                    .Select(r => r.Chars / ((r.DurationMs - r.TtftMs) / 1000.0))
                    .ToList();
                if (genSpeeds.Count > 0)
                {
                    log.Line($"4) Скорость генерации ответа, симв/с: avg {genSpeeds.Average().ToString("0.0", Inv)} | p50 {Percentile(genSpeeds, 50).ToString("0.0", Inv)}");
                }

                log.Line($"5) Объём ответов: {ok.Count} ответов | {ok.Sum(r => r.Chars)} симв. | {ok.Sum(r => r.Chunks)} чанков | avg {ok.Average(r => r.Chars).ToString("0", Inv)} симв. на ответ");
            }

            if (errorCount > 0)
            {
                log.Line("Ошибки:");
                foreach (RequestResult r in all.Where(r => r.Status != "OK").Take(20))
                {
                    log.Line($"  #{r.Number} {r.Status} {r.Error}");
                }
            }
        }

        private static double Percentile(List<double> values, double percentile)
        {
            List<double> sorted = values.OrderBy(v => v).ToList();
            if (sorted.Count == 1)
            {
                return sorted[0];
            }
            double position = (sorted.Count - 1) * percentile / 100.0;
            int lower = (int)Math.Floor(position);
            int upper = (int)Math.Ceiling(position);
            if (lower == upper)
            {
                return sorted[lower];
            }
            return sorted[lower] + (sorted[upper] - sorted[lower]) * (position - lower);
        }

        private static LoadTestConfig LoadConfig()
        {
            string? configPath = new[]
            {
                Path.Combine(AppContext.BaseDirectory, "appsettings.json"),
                Path.Combine(Directory.GetCurrentDirectory(), "appsettings.json")
            }.FirstOrDefault(File.Exists);

            if (configPath == null)
            {
                throw new FileNotFoundException("appsettings.json не найден рядом с приложением или в текущей папке");
            }

            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
            LoadTestConfig? config = JsonSerializer.Deserialize<LoadTestConfig>(File.ReadAllText(configPath), options);
            if (config == null)
            {
                throw new InvalidDataException("пустой конфиг");
            }
            if (config.DurationMinutes <= 0)
            {
                throw new InvalidDataException("durationMinutes должен быть больше 0");
            }
            if (config.Concurrency <= 0)
            {
                throw new InvalidDataException("concurrency должен быть больше 0");
            }
            if (config.RequestTimeoutSeconds <= 0)
            {
                throw new InvalidDataException("requestTimeoutSeconds должен быть больше 0");
            }
            return config;
        }

        private static string ResolveQuestionsPath(string configuredPath)
        {
            if (Path.IsPathRooted(configuredPath))
            {
                if (File.Exists(configuredPath))
                {
                    return configuredPath;
                }
                throw new FileNotFoundException($"Файл вопросов не найден: {configuredPath}");
            }

            string cwdCandidate = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), configuredPath));
            if (File.Exists(cwdCandidate))
            {
                return cwdCandidate;
            }

            string baseCandidate = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, configuredPath));
            if (File.Exists(baseCandidate))
            {
                return baseCandidate;
            }

            throw new FileNotFoundException($"Файл вопросов не найден: {configuredPath} (искали в {cwdCandidate} и {baseCandidate})");
        }

        private static string CreateLogFolder(string baseDir, int durationMinutes, DateTime startedAt)
        {
            string folderName = $"load-test-{startedAt:dd-MM-yyyy}-{startedAt:HH-mm}-{durationMinutes}min";
            string path = Path.Combine(baseDir, folderName);
            int suffix = 2;
            while (Directory.Exists(path))
            {
                path = Path.Combine(baseDir, $"{folderName}-{suffix}");
                suffix++;
            }
            Directory.CreateDirectory(path);
            return path;
        }

        private sealed class LoadTestConfig
        {
            public string ChatUrl { get; set; } = "";
            public string QuestionsFile { get; set; } = "src-workflow/questions-to-LLM.txt";
            public int DurationMinutes { get; set; } = 2;
            public int Concurrency { get; set; } = 1;
            public int RequestTimeoutSeconds { get; set; } = 300;
        }

        private sealed class RequestResult
        {
            public int Number { get; set; }
            public string Question { get; set; } = "";
            public string Status { get; set; } = "";
            public string Error { get; set; } = "";
            public double DurationMs { get; set; }
            public double TtftMs { get; set; }
            public int Chunks { get; set; }
            public int Chars { get; set; }
        }

        private sealed class RunLogger : IDisposable
        {
            private readonly object _sync = new();
            private readonly StreamWriter _file;

            public RunLogger(string folderPath, string fileName)
            {
                _file = new StreamWriter(Path.Combine(folderPath, fileName), append: false, new UTF8Encoding(false)) { AutoFlush = true };
            }

            public void Line(string text)
            {
                lock (_sync)
                {
                    Console.WriteLine(text);
                    _file.WriteLine(text);
                }
            }

            public void Dispose()
            {
                _file.Dispose();
            }
        }
    }
}
