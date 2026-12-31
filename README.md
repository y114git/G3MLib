<!-- markdownlint-disable MD013 MD033 MD041 -->

<h1 align="center">G3MLib</h1>
<p align="center">
  .NET library for reading, writing, analyzing, decompiling, patching, and merging GameMaker data.win files.
</p>

<p align="center">
  <a href="https://www.nuget.org/packages/G3MLib"><img src="https://img.shields.io/nuget/v/G3MLib?style=for-the-badge" alt="NuGet version"></a>
  <a href="https://www.nuget.org/packages/G3MLib"><img src="https://img.shields.io/nuget/dt/G3MLib?style=for-the-badge" alt="NuGet downloads"></a>
  <a href="LICENSE"><img src="https://img.shields.io/github/license/y114git/G3MLib?style=for-the-badge" alt="License"></a>
  <img src="https://img.shields.io/badge/.NET-10.0-512BD4?style=for-the-badge&logo=dotnet&logoColor=white" alt=".NET 10">
</p>

<p align="center">
  <a href="https://www.nuget.org/packages/G3MLib">NuGet</a>
  ·
  <a href="https://g3m.gitbook.io/g3mwiki/main/g3mlib">Wiki</a>
  ·
  <a href="https://github.com/y114git/G3MLib/issues">Issues</a>
  ·
  <a href="CHANGELOG.md">Changelog</a>
  ·
  <a href="https://discord.gg/2MFdvFfD9a">Discord</a>
  ·
  <a href="https://t.me/y_hometg">Telegram</a>
</p>

<p align="center">
  <a href="https://g3m.gitbook.io/g3mwiki/main/g3mlib/comparison">What is the difference between G3MLib and UndertaleModLib?</a>
</p>

The `G3MLib.Analyzer` namespaces provide GML compilation, decompilation, bytecode analysis, and game-specific macro resolution.

The `G3MLib.DataFile` namespaces provide the data-file model, I/O, project serialization, and scripting APIs.

The `G3MLib.Modding` namespaces provide patch creation and application, patch merging, diff reports, resource import/export, integrity repair, caching, and xdelta execution. Hosts supply their own UI through the library's log and progress events.

The `G3MLib.Packages` namespace provides `ArchivePaths`, `ZipRewrite`, and `ApkPackage` for resolving paths into archives and APKs (for example `game.apk/assets/game.droid`, `mods/pack.7z(password)/data.win`, or `outer.zip/inner.apk/assets/game.droid`), extracting needed files and side files safely to a temporary folder, and loading or creating APK signing keys. An inline password follows the archive name in parentheses and ends at the first `)` that is at the end of the path or immediately followed by `/` or `\`, so passwords may contain spaces, brackets, and slashes as long as they do not contain `)/` or `)\`; existing paths on disk always take precedence. Use `ArchivePaths.Mask` before logging or saving user-supplied paths.

Use `Output` to add or replace an entry, `Remove` to delete it, or `Rename` to move it to a new path relative to the archive root. `CommitAsync` writes the changes atomically. It supports unencrypted ZIP, JAR, APK, APK containers, 7z, TAR, TAR.GZ and TAR.BZ2, including nested archives with writable layers. A solid 7z is read in one pass and rewritten with the same file contents. APKs are aligned and signed again.

For `ProjectContext` scripts, set `ScriptMessageHandler` and `ScriptWarningHandler` to receive text output. Interactive dialogs and opening URLs require a host implementation of `IScriptInterface`; the default context does not launch applications.

For xdelta operations, configure the executable supplied by your application before invoking patch services:

```csharp
XDeltaService.DefaultExecutablePath = xdeltaPath;
```

For concurrent host operations, use `LogService.BeginScope(messageCallback, progressCallback)` to route each operation's messages separately and `XDeltaService.UseExecutable(xdeltaPath)` to override its executable without changing the process default. Dispose both scopes after the awaited operation completes.

`G3MProjectService.Export` takes an `IProgress<BatchProgress>` (resources done, total, name of the resource just written) and a `CancellationToken`. A cancelled export leaves the project folder as it was. `G3MProjectService.Update` writes only the resources you name into an existing project folder, with the same files a full export writes for them, so a rename needs the renamed resource and the resources that refer to it, not a full export.

`GameMakerIO.ReadAsync` and `WriteAsync` report progress and accept cancellation. Use `ReferenceIndex` and `RenameService` to find usages and unreferenced assets or rename a resource with undo. Use `CodeImportGroup` to compile changes into a data file with a result for each operation. The [API index](https://github.com/y114git/G3MWiki/blob/main/G3MLib/api-index.md) lists the resource, texture, audio, script and GameMaker `.yy` APIs, along with the rules for sharing a model between threads.

## Install

G3MLib 1.2.0 targets .NET 10. The Android target requires Android 8 (API 26) or later.

```shell
dotnet add package G3MLib
```

## Benchmarks

Measured on 2026-12-04 (G3MLib 1.1.9) using the `data.win` of DELTARUNE Chapter 5 (165,423,612 bytes), Windows x64, .NET 10 Release, Intel Core Ultra 7 155H, and 31 GiB RAM. Tiered compilation was disabled for both libraries with `DOTNET_TieredCompilation=0`. Times are medians, with minimum–maximum in parentheses. MiB columns measure total managed allocations across all threads, not peak memory or native ImageMagick allocations.

The machine was idle during both runs (no other builds or programs were started), and the tables come from one `--compare` run and one `--full` run. Run-to-run variation on this laptop is still visible in the ranges: judge a row by its minimum–maximum range, not its median alone, and rerun on your own hardware.

The six directly compared operations (complete read, general-information read, write, parse, compile, decompile) come from one `--compare` run: seven measured batches after three warm-up batches, alternating library order each round in the same process. Each batch contains 64 parsing or compilation operations, 16 general-information reads, or one full read, write, or decompilation. Every other row comes from one `--full` run on the same file (three measured runs after one warm-up). Garbage collection runs before each measurement, outside the timer.

Comparison sources: [UndertaleModLib f43e12c](https://github.com/UnderminersTeam/UndertaleModTool/tree/f43e12c445c37d50dc6244caa12ccab232983f3f) and [Underanalyzer 4ff50a8](https://github.com/UnderminersTeam/Underanalyzer/tree/4ff50a866b4c1a7acee8cebe6a56d6a48709b453). Every ratio uses one rule: the compared library's median divided by G3MLib's median, printed with two decimals. A ratio above 1 means G3MLib's median was lower. The verdict is computed from the ranges: when the minimum–maximum ranges of the two libraries overlap it reads "no clear difference", otherwise it names the library whose whole range is lower. `--compare --markdown` prints these rows. A dash means no equivalent operation was measured, not that the other library cannot perform it.

G3MLib is not faster in every row. Writing a complete data file had a ratio of 0.87 and compiling GML source 0.88, so UndertaleModLib's and Underanalyzer's medians were lower there; parsing (1.00) had equal medians. The ranges overlap in all three, so there is no clear difference. G3MLib allocated slightly more than Underanalyzer while decompiling (26.497 MiB against 24.913 MiB). The ranges favor G3MLib for the complete read, the general-information read and decompilation. This is one run on one machine, so treat the size of those gaps as approximate.

| Operation | G3MLib, ms | UndertaleModLib, ms | Underanalyzer, ms | Time ratio | Verdict | G3MLib, MiB | UndertaleModLib, MiB | Underanalyzer, MiB |
| --- | ---: | ---: | ---: | ---: | --- | ---: | ---: | ---: |
| Read complete data file | 782.091 (749.444–806.822) | 1,235.966 (1,207.532–1,420.373) | — | 1.58× | G3MLib faster | 293.034 | 432.511 | — |
| Read general information only | 0.332 (0.297–0.360) | 2.683 (2.420–3.451) | — | 8.08× | G3MLib faster | 0.366 | 13.370 | — |
| Write complete data file to memory | 829.650 (710.312–869.316) | 721.105 (685.008–925.425) | — | 0.87× | no clear difference | 689.264 | 689.557 | — |
| Hash all resources | 756.165 (734.510–815.717) | — | — | — | — | 1,386.114 | — | — |
| Compute MD5 synchronously | 303.134 (278.820–310.676) | — | — | — | — | 2.108 | — | — |
| Compute MD5 asynchronously | 261.053 (257.049–288.154) | — | — | — | — | 2.043 | — | — |
| Build data-info snapshot | 2.685 (2.637–2.786) | — | — | — | — | 1.761 | — | — |
| Write analysis cache | 36.602 (36.191–37.082) | — | — | — | — | 0.142 | — | — |
| Read analysis cache | 316.083 (301.237–321.112) | — | — | — | — | 17.626 | — | — |
| Export all sprite metadata and PNG frames | 34,428.589 (34,191.791–34,486.231) | — | — | — | — | 2,323.468 | — | — |
| Parse 200-line GML source | 0.170 (0.145–0.358) | — | 0.169 (0.146–0.267) | 1.00× | no clear difference | 0.269 | — | 0.268 |
| Compile 200-line GML source | 0.189 (0.160–0.202) | — | 0.167 (0.150–0.201) | 0.88× | no clear difference | 0.331 | — | 0.322 |
| Decompile largest code entry (47,679 instructions) | 17.183 (16.407–19.982) | — | 24.218 (20.837–27.540) | 1.41× | G3MLib faster | 26.497 | — | 24.913 |
| Validate patch | 252.209 (252.190–271.352) | — | — | — | — | 2.090 | — | — |
| Create patch | 4,786.633 (4,634.711–5,048.851) | — | — | — | — | 3,795.111 | — | — |
| Apply patch | 3,815.877 (3,680.094–4,131.922) | — | — | — | — | 1,334.620 | — | — |
| Create standard diff report | 9,542.831 (9,387.265–9,830.741) | — | — | — | — | 5,259.618 | — | — |
| Create full diff report | 9,620.503 (9,326.523–9,640.964) | — | — | — | — | 5,280.357 | — | — |
| Merge 2 independent patches | 1,283.204 (1,217.041–1,344.422) | — | — | — | — | 410.407 | — | — |
| Merge 4 independent patches | 1,273.395 (1,245.255–1,356.223) | — | — | — | — | 412.640 | — | — |
| Merge 8 independent patches | 1,419.083 (1,291.291–1,670.632) | — | — | — | — | 416.776 | — | — |
| Merge and apply 8 independent patches | 5,351.982 (5,286.304–5,436.554) | — | — | — | — | 1,836.991 | — | — |
| Build reference index | 261.676 (259.643–301.043) | — | — | — | — | 223.666 | — | — |
| Rename 100 sprites (plan, apply, undo) | 114.039 (109.786–114.423) | — | — | — | — | 2.840 | — | — |
| Plan texture page repack | 87,355.080 (85,669.364–87,823.538) | — | — | — | — | 10,221.749 | — | — |
| Import all sprites into a new data file | 86,948.399 (74,757.910–91,806.992) | — | — | — | — | 2,053.430 | — | — |

The repack row only computes a plan and decodes every texture page of the game; the sprite import row imports the 23,726 exported PNG frames of the sprite export row into an empty data file, including packing and mask generation.

Reads reopen the file with a warm filesystem cache. Writes serialize an already loaded model to memory. The comparison checks room, code, and string counts, plus the selected code entry's instruction count. The upstream partial reader accepts its expected unread-tail warning; other warnings fail the run.

GML input contains 200 lines, from `var value0 = 0 + 1;` through `var value199 = 199 + 1;`, with a fresh mock game context per operation. Parsing includes tokenization and parse-tree post-processing; compilation also generates bytecode, without linking. Decompilation includes a fresh global context and function lookup initialization: G3MLib's context for its analyzer, UndertaleModLib's context for Underanalyzer. These timings include that integration work. The ranges overlap for parsing and compilation, so those medians show no speed difference between the libraries.

Hashing covers every resource. Cache writes serialize precomputed hashes, resource names, ordering, and the information snapshot; cache reads include source validation. Sprite export writes metadata and all PNG frames to a temporary directory, reusing output paths after warm-up. The harness checks the exported frame count. Directory cleanup is outside the timer.

Patch creation compares the input with a copy whose first room is one pixel wider. Validation checks that patch against the input; application writes a new data file. Diff reports compare the same pair without a supplied analysis cache. Merge operations combine patches changing 2, 4, or 8 different rooms. Application includes staged output validation and rollback support. The harness reads the applied and merged files and checks the room widths. These rows measure room-only changes.

### Reproduce

Set `DOTNET_TieredCompilation=0` in the benchmark process environment to match these measurements. For read/write, resource hashing, and MD5 across one or more files:

```shell
dotnet run --project G3MLib.Benchmarks -c Release -- path/to/data.win
```

For all operations, supply a data file with at least eight rooms. Sprite export and patch tests require temporary disk space and several minutes:

```shell
dotnet run --project G3MLib.Benchmarks -c Release -- --full path/to/data.win
```

For the direct comparison, check out the UndertaleModTool revision above with its Underanalyzer submodule, then pass its source directory:

```shell
dotnet run --project G3MLib.Benchmarks -c Release -p:UndertaleModToolPath=/path/to/UndertaleModTool -- --compare path/to/data.win
```

The optional upstream reference belongs only to the benchmark project. G3MLib has no dependency on UndertaleModLib or an application host. Game assets are not distributed with the benchmark. Results depend on input, runtime, filesystem cache, native codecs, power settings, and system load.

## Script compatibility

`G3MLib.ScriptCompat` compiles every `.csx` script under a folder against the G3MLib script host and runs those that need no dialog on a copy of a data file, then writes a report:

```shell
dotnet run --project G3MLib.ScriptCompat -c Release -- <scripts folder> <data file> <work folder> <report.md>
```

## License

G3MLib is GPL-3.0-only. It includes some UndertaleModLib-derived code under GPL-3.0 and Underanalyzer-derived code under MPL-2.0. See [LICENSE](LICENSE) and the license notices in the repository.
