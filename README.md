# Frame Pacing Gate

Detect frame-time regressions separately for each game scenario and phase.
Average FPS can look fine while a fight stutters; this tool reports p50, p95 and
p99 frame times, hitches per 1,000 frames, and the longest run of hitching frames.

## Quick start

Build with the .NET 8 SDK. The bundled synthetic example contains a regression
in Factory / Battle and an unchanged Factory / Explore. It returns 1.

~~~sh
dotnet build -c Release
dotnet bin/Release/net8.0/FramePacingGate.dll baseline.csv candidate.csv --min-samples 5
~~~

Exit codes: **0** all groups pass, **1** one or more complete groups exceed a
budget, **2** the inputs or arguments are invalid or one or more groups cannot
be compared. Validly parsed CSV yields JSON on stdout; an invalid row, file, or
argument reports to stderr instead. Exit 2 takes precedence over a regression
if a different group is missing or undersampled. The JSON includes per-group
metrics and budget violations and is ordered by scenario, then phase.

## Input contract

Use UTF-8, optionally with a BOM, and the exact header shown below. Empty lines
after the header are ignored. This is a strict, unquoted CSV variant: three
comma-separated fields; labels of 1–80 ASCII characters, starting with a letter,
digit or underscore, and then letters, digits, underscores, spaces, periods or
hyphens; no trailing spaces. Names are case-sensitive. Frame time is a
positive dot-decimal from 0.001 through 1000000 ms, with at most nine fractional
digits; no commas, signs, whitespace, scientific notation or quotation marks.

~~~csv
scenario,phase,frame_ms
Factory,Explore,16.2
Factory,Battle,39.5
~~~

Rows for a group must be in that group's chronological order. Different groups
can be interleaved; hitch streaks count only within each group's subsequence.
Collect both builds on comparable hardware, with the same settings, scene,
warmup and input replay. A phase discontinuity should have a distinct label
if it would falsely join consecutive runs.

## Budgets

| Option | Default | Meaning |
| --- | ---: | --- |
| --min-samples | 100 | Minimum sample count per trace and group |
| --hitch-ms | 33.333 | Inclusive threshold in milliseconds |
| --p50-max-increase-pct | 5 | Maximum increase over baseline p50 |
| --p95-max-increase-pct | 10 | Maximum increase over baseline p95 |
| --p99-max-increase-pct | 15 | Maximum increase over baseline p99 |
| --hitches-per-1000-max-increase | 5 | Maximum added hitches per 1,000 frames |
| --streak-max-increase | 1 | Maximum added frames in longest hitch streak |

Budgets fail only when strictly exceeded. Percentiles use the exact nearest rank
(sorted value at one-indexed rank ceil(percentile × sample count)). Rates
normalize for unequal sample counts. Exact threshold-and-budget comparisons are
not rounded to the displayed report precision. Percentiles retain all sample
values in memory and sort within groups. Tune budgets for your scenario; the
defaults are starting points, not universal recommendations.

## Tests and Windows build

~~~sh
dotnet build -c Release
python3 tests.py
dotnet publish -c Release -r win-x64 --self-contained false
~~~

The tests launch the actual compiled CLI; use the DOTNET environment variable
to specify a host outside PATH. The Windows build needs the .NET 8 Runtime.

MIT licensed. See LICENSE.
