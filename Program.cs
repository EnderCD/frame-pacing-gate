using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

internal static class Program
{
    private const string Usage = """
        Usage: frame-pacing-gate BASELINE.csv CANDIDATE.csv [options]
          --min-samples N                      default 100 per group in both files
          --hitch-ms MS                        default 33.333; equality is a hitch
          --p50-max-increase-pct PCT            default 5
          --p95-max-increase-pct PCT            default 10
          --p99-max-increase-pct PCT            default 15
          --hitches-per-1000-max-increase NUM   default 5 (absolute rate difference)
          --streak-max-increase N              default 1 (frames)
        """;
    private static readonly JsonSerializerOptions Json = new()
        { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly Regex Label = new(@"^[a-zA-Z0-9_][a-zA-Z0-9_. -]{0,79}$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private sealed record Budget(int MinSamples = 100, decimal HitchMs = 33.333m,
        decimal P50MaxIncreasePct = 5m, decimal P95MaxIncreasePct = 10m,
        decimal P99MaxIncreasePct = 15m, decimal HitchesPer1000MaxIncrease = 5m,
        int StreakMaxIncrease = 1);
    private sealed record Metrics(int Samples, decimal P50Ms, decimal P95Ms, decimal P99Ms,
        int Hitches, decimal HitchesPer1000, int LongestHitchStreak);
    private sealed record Exceeded(string Metric, decimal Increase, decimal Maximum);
    private sealed record GroupReport(string Scenario, string Phase, string Status,
        Metrics? Baseline, Metrics? Candidate, string? Reason, IReadOnlyList<Exceeded> Exceeded);
    private readonly record struct Group(string Scenario, string Phase);

    private sealed class Samples(decimal threshold)
    {
        private readonly List<decimal> times = [];
        private int hitches, streak, longest;

        public void Add(decimal ms)
        {
            times.Add(ms);
            if (ms >= threshold)
            {
                hitches++;
                streak++;
                longest = Math.Max(longest, streak);
            }
            else streak = 0;
        }

        public Metrics Summarize()
        {
            times.Sort();
            decimal Rank(int percentile) => times[(int)(((long)percentile * times.Count + 99) / 100) - 1];
            return new(times.Count, Rank(50), Rank(95), Rank(99),
                hitches, 1000m * hitches / times.Count, longest);
        }
    }

    private static int Main(string[] args)
    {
        if (args is ["--help"] or ["-h"])
        {
            Console.WriteLine(Usage);
            return 0;
        }

        try
        {
            if (args.Length < 2 || (args.Length - 2) % 2 != 0)
                throw new ArgumentException(Usage);
            Budget budget = ParseBudget(args);
            var baseline = Read(args[0], budget.HitchMs);
            var candidate = Read(args[1], budget.HitchMs);
            var groups = baseline.Keys.Union(candidate.Keys)
                .OrderBy(g => g.Scenario, StringComparer.Ordinal)
                .ThenBy(g => g.Phase, StringComparer.Ordinal);
            var report = new List<GroupReport>();
            bool invalid = false, regressed = false;
            foreach (var group in groups)
            {
                baseline.TryGetValue(group, out var before);
                candidate.TryGetValue(group, out var after);
                string? error = before is null ? "missing_baseline" : after is null ? "missing_candidate"
                    : before.Samples < budget.MinSamples && after.Samples < budget.MinSamples ? "too_few_both"
                    : before.Samples < budget.MinSamples ? "too_few_baseline"
                    : after.Samples < budget.MinSamples ? "too_few_candidate" : null;
                if (error is not null)
                {
                    invalid = true;
                    report.Add(new(group.Scenario, group.Phase, "incomparable", before, after, error, []));
                    continue;
                }
                List<Exceeded> exceeded = Compare(before!, after!, budget);
                regressed |= exceeded.Count > 0;
                report.Add(new(group.Scenario, group.Phase, exceeded.Count == 0 ? "pass" : "regression",
                    before, after, null, exceeded));
            }
            invalid |= report.Count == 0;
            string status = invalid ? "incomparable" : regressed ? "regression" : "pass";
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                status, budget, groups = report,
                reason = report.Count == 0 ? "no_samples" : null
            }, Json));
            return invalid ? 2 : regressed ? 1 : 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.Error.WriteLine(e.Message);
            return 2;
        }
    }

    private static Budget ParseBudget(string[] args)
    {
        Budget budget = new();
        HashSet<string> seen = new(StringComparer.Ordinal);
        for (int i = 2; i < args.Length; i += 2)
        {
            string option = args[i], value = args[i + 1];
            if (!seen.Add(option)) throw new ArgumentException($"Duplicate option: {option}");
            decimal Num(decimal min, decimal max) => TryDecimal(value, out decimal number)
                && number >= min && number <= max ? number :
                throw new ArgumentException($"Invalid value for {option}: expected {min.ToString(Invariant)} through {max.ToString(Invariant)}.");
            int Int(int min) => int.TryParse(value, NumberStyles.None, Invariant, out int number) && number >= min
                ? number : throw new ArgumentException($"Invalid value for {option}: expected integer >= {min}.");
            budget = option switch
            {
                "--min-samples" => budget with { MinSamples = Int(1) },
                "--hitch-ms" => budget with { HitchMs = Num(.001m, 1_000_000m) },
                "--p50-max-increase-pct" => budget with { P50MaxIncreasePct = Num(0, 100_000m) },
                "--p95-max-increase-pct" => budget with { P95MaxIncreasePct = Num(0, 100_000m) },
                "--p99-max-increase-pct" => budget with { P99MaxIncreasePct = Num(0, 100_000m) },
                "--hitches-per-1000-max-increase" => budget with { HitchesPer1000MaxIncrease = Num(0, 1000) },
                "--streak-max-increase" => budget with { StreakMaxIncrease = Int(0) },
                _ => throw new ArgumentException($"Unknown option: {option}")
            };
        }
        return budget;
    }

    private static Dictionary<Group, Metrics> Read(string path, decimal hitchMs)
    {
        var rows = new Dictionary<Group, Samples>();
        using var reader = new StreamReader(path, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false);
        int lineNumber = 1;
        string? header = reader.ReadLine()?.TrimStart('\uFEFF');
        if (header != "scenario,phase,frame_ms")
            throw new IOException($"{path}:1: expected scenario,phase,frame_ms header.");
        while (reader.ReadLine() is string line)
        {
            lineNumber++;
            if (line.Length == 0) continue;
            string[] parts = line.Split(',');
            if (parts.Length != 3 || !IsLabel(parts[0]) || !IsLabel(parts[1]) ||
                !TryDecimal(parts[2], out decimal ms) || ms < .001m || ms > 1_000_000m)
                throw new IOException($"{path}:{lineNumber}: invalid row; expected scenario,phase,frame_ms.");
            var group = new Group(parts[0], parts[1]);
            if (!rows.TryGetValue(group, out var series))
                rows.Add(group, series = new Samples(hitchMs));
            series.Add(ms);
        }
        return rows.ToDictionary(pair => pair.Key, pair => pair.Value.Summarize());
    }

    private static bool IsLabel(string value) =>
        value.Length is > 0 and <= 80 && value[^1] != ' ' && Label.IsMatch(value);

    private static bool TryDecimal(string value, out decimal number)
    {
        number = 0;
        if (value.Length == 0 || value[0] == '.' || value[^1] == '.') return false;
        // Bound precision so decimal.TryParse cannot silently round long values.
        int point = value.IndexOf('.');
        int integral = point < 0 ? value.Length : point;
        if (integral > 7 || (point >= 0 && value.Length - point - 1 > 9)) return false;
        return value.All(c => char.IsAsciiDigit(c) || c == '.') &&
            decimal.TryParse(value, NumberStyles.AllowDecimalPoint, Invariant, out number);
    }

    private static List<Exceeded> Compare(Metrics a, Metrics b, Budget limit)
    {
        var result = new List<Exceeded>();
        void Check(string name, decimal delta, decimal max, bool? exceeded = null)
        {
            if (exceeded ?? delta > max) result.Add(new(name, delta, max));
        }
        void Percent(string name, decimal before, decimal after, decimal max)
        {
            decimal scaledDelta = 100m * (after - before);
            Check(name, scaledDelta / before, max, scaledDelta > before * max);
        }
        Percent("p50Ms", a.P50Ms, b.P50Ms, limit.P50MaxIncreasePct);
        Percent("p95Ms", a.P95Ms, b.P95Ms, limit.P95MaxIncreasePct);
        Percent("p99Ms", a.P99Ms, b.P99Ms, limit.P99MaxIncreasePct);
        // Cross-multiply exact counts so ties do not regress from rate display rounding.
        decimal scaledHitchDelta = 1000m * ((decimal)b.Hitches * a.Samples - (decimal)a.Hitches * b.Samples);
        decimal denominator = (decimal)a.Samples * b.Samples;
        Check("hitchesPer1000", scaledHitchDelta / denominator, limit.HitchesPer1000MaxIncrease,
            scaledHitchDelta > limit.HitchesPer1000MaxIncrease * denominator);
        Check("longestHitchStreak", b.LongestHitchStreak - a.LongestHitchStreak, limit.StreakMaxIncrease);
        return result;
    }
}
