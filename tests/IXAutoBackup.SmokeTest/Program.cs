using IXAutoBackup.Core.Compression;
using IXAutoBackup.Core.Engine;
using IXAutoBackup.Core.Licensing;
using IXAutoBackup.Core.Models;
using IXAutoBackup.Core.Scheduling;
using IXAutoBackup.Core.State;
using IXAutoBackup.Core.Util;
using IXAutoBackup.Core.Updating;
using IXAutoBackup.Core.Verification;

namespace IXAutoBackup.SmokeTest;

internal static class Program
{
    private static int _failures;

    private static int Main(string[] args)
    {
        // Manual end-to-end run against the real GitHub release:
        // dotnet run --project tests\IXAutoBackup.SmokeTest -c Release -- --live-update
        if (args.Any(a => a.Equals("--live-update", StringComparison.OrdinalIgnoreCase)))
            return RunLiveUpdateCheck();

        var root = Path.Combine(Path.GetTempPath(), "ixab-smoke-" + Guid.NewGuid().ToString("N"));
        try
        {
            RunScenarios(root);
        }
        catch (Exception ex)
        {
            Console.WriteLine("FAIL unexpected exception: " + ex);
            _failures++;
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        }

        Console.WriteLine();
        Console.WriteLine(_failures == 0 ? "ALL TESTS PASSED" : $"{_failures} TEST(S) FAILED");
        return _failures == 0 ? 0 : 1;
    }

    private static void RunScenarios(string root)
    {
        var src = Path.Combine(root, "src");
        Directory.CreateDirectory(Path.Combine(src, "sub"));
        File.WriteAllText(Path.Combine(src, "a.txt"), "AAA");
        File.WriteAllText(Path.Combine(src, "sub", "b.txt"), "BBB");
        File.WriteAllText(Path.Combine(src, "c.txt"), "CCC");

        var dest = Path.Combine(root, "dest");
        Directory.CreateDirectory(dest);

        var engine = new BackupEngine();
        var task = new BackupTask
        {
            Name = "T1",
            Sources = new List<string> { src },
            Destination = dest,
            Type = BackupType.Full
        };
        string TaskDir() => Path.Combine(dest, "T1");

        // 1. Full backup copies every file
        var r1 = engine.Run(task);
        Check(r1.Success, $"full backup succeeds ({r1.Message})");
        var full1 = FindEntry(TaskDir(), "_full", isFile: false);
        Check(full1 is not null, "full backup created a dated run folder");
        if (full1 is not null)
            CompareTrees(src, full1, "full run");

        // 2. Incremental copies only the changed file
        File.WriteAllText(Path.Combine(src, "a.txt"), "AAA2");
        task.Type = BackupType.Incremental;
        var r2 = engine.Run(task);
        Check(r2.Success, $"incremental backup succeeds ({r2.Message})");
        var inc = FindEntry(TaskDir(), "_incremental", isFile: false);
        Check(inc is not null, "incremental run folder created");
        if (inc is not null)
        {
            var names = Directory.GetFiles(inc, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(inc, f)).ToList();
            Check(names.Count == 1 && names[0].Equals("a.txt", StringComparison.OrdinalIgnoreCase),
                $"incremental copied only changed file (got: {string.Join(", ", names)})");
            Check(File.ReadAllText(Path.Combine(inc, "a.txt")) == "AAA2",
                "incremental copy has new content");
        }

        // 3. Differential copies everything changed since the last full backup
        File.WriteAllText(Path.Combine(src, "c.txt"), "CCC2");
        task.Type = BackupType.Differential;
        var r3 = engine.Run(task);
        Check(r3.Success, $"differential backup succeeds ({r3.Message})");
        var diff = FindEntry(TaskDir(), "_differential", isFile: false);
        Check(diff is not null, "differential run folder created");
        if (diff is not null)
        {
            var names = Directory.GetFiles(diff, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(diff, f))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            Check(names.Contains("a.txt") && names.Contains("c.txt") && !names.Contains("b.txt"),
                $"differential contains files changed since full (got: {string.Join(", ", names)})");
        }

        // 3b. Differential with NO prior full run: the first run must establish
        //     the baseline, otherwise every future run re-copies everything.
        var dFirst = new BackupTask
        {
            Name = "DFirst",
            Sources = new List<string> { src },
            Destination = dest,
            Type = BackupType.Differential
        };
        string DFirstDir() => Path.Combine(dest, "DFirst");

        var dr1 = engine.Run(dFirst);
        Check(dr1.Success, $"first-ever differential succeeds ({dr1.Message})");
        Check(dr1.FilesCopied == 3,
            $"first-ever differential backs up all 3 files (got {dr1.FilesCopied})");
        var dState = StateStore.Load(DFirstDir());
        Check(dState.FullSnapshot.Count == 3,
            $"first differential establishes the full baseline (got {dState.FullSnapshot.Count} entries)");

        var dr2 = engine.Run(dFirst); // nothing changed since the baseline run
        Check(dr2.Success && dr2.FilesCopied == 0 && dr2.FilesSkipped == 3,
            $"second differential skips every unchanged file (copied {dr2.FilesCopied}, skipped {dr2.FilesSkipped})");

        File.WriteAllText(Path.Combine(src, "sub", "b.txt"), "BBB2");
        var dr3 = engine.Run(dFirst);
        Check(dr3.Success && dr3.FilesCopied == 1 && dr3.FilesSkipped == 2,
            $"differential after a change copies only that file (copied {dr3.FilesCopied}, skipped {dr3.FilesSkipped})");

        File.WriteAllText(Path.Combine(src, "d.txt"), "DDD"); // brand-new file
        var dr4 = engine.Run(dFirst);
        Check(dr4.Success && dr4.FilesCopied == 2 && dr4.FilesSkipped == 2,
            $"dated differential stays cumulative since the full (copied {dr4.FilesCopied}, skipped {dr4.FilesSkipped})");

        // 3c. Single-folder differential (SeparatedBackups=false): the fixed
        //     folder already holds every earlier copy, so the baseline advances
        //     and each run copies only modified files and new files.
        var dFixed = new BackupTask
        {
            Name = "DFixed",
            Sources = new List<string> { src },
            Destination = dest,
            Type = BackupType.Differential,
            SeparatedBackups = false
        };
        string DFixedDir() => Path.Combine(dest, "DFixed");

        var fx1 = engine.Run(dFixed);
        Check(fx1.Success && fx1.FilesCopied == 4,
            $"fixed-folder first run backs up all files (copied {fx1.FilesCopied})");
        Check(StateStore.Load(DFixedDir()).FullSnapshot.Count == 4,
            "fixed-folder first run establishes the baseline");

        File.WriteAllText(Path.Combine(src, "a.txt"), "AAA3");
        var fx2 = engine.Run(dFixed);
        Check(fx2.Success && fx2.FilesCopied == 1 && fx2.FilesSkipped == 3,
            $"fixed-folder differential copies only the modified file (copied {fx2.FilesCopied}, skipped {fx2.FilesSkipped})");

        File.WriteAllText(Path.Combine(src, "e.txt"), "EEE");
        var fx3 = engine.Run(dFixed);
        Check(fx3.Success && fx3.FilesCopied == 1 && fx3.FilesSkipped == 4,
            $"fixed-folder differential copies only the new file (copied {fx3.FilesCopied}, skipped {fx3.FilesSkipped})");

        // 4. ZIP compression round-trip
        task.Type = BackupType.Full;
        task.Compress = true;
        var r4 = engine.Run(task);
        Check(r4.Success, $"compressed backup succeeds ({r4.Message})");
        var zip = FindEntry(TaskDir(), "_full.zip", isFile: true);
        Check(zip is not null, "ZIP archive created");
        if (zip is not null)
        {
            var extract = Path.Combine(root, "extract-zip");
            ArchiveReader.ExtractAll(zip, extract);
            CompareTrees(src, extract, "zip extract");
        }

        // 5. Encrypted archive round-trip + wrong password rejected
        task.Encrypt = true;
        task.Password = "correct-horse";
        var r5 = engine.Run(task);
        Check(r5.Success, $"encrypted backup succeeds ({r5.Message})");
        var ixb = FindEntry(TaskDir(), "_full.ixb", isFile: true);
        Check(ixb is not null, "encrypted .ixb archive created");
        if (ixb is not null)
        {
            var extract = Path.Combine(root, "extract-ixb");
            ArchiveReader.ExtractAll(ixb, extract, "correct-horse");
            CompareTrees(src, extract, "encrypted extract");

            var threw = false;
            try { ArchiveReader.ExtractAll(ixb, Path.Combine(root, "extract-bad"), "wrong-password"); }
            catch { threw = true; }
            Check(threw, "wrong password is rejected");
        }

        // 5b. Streaming ArchiveExtractor â€” powers the standalone IX Backup Decryptor
        if (ixb is not null)
        {
            Check(ArchiveExtractor.IsEncrypted(ixb), "extractor detects encrypted .ixb");
            if (zip is not null)
                Check(!ArchiveExtractor.IsEncrypted(zip), "extractor detects plain ZIP");

            var progress = new SyncProgress();
            var extract2 = Path.Combine(root, "extract-ixb2");
            var xResult = ArchiveExtractor.Extract(ixb, extract2, "correct-horse", progress);
            Check(xResult.FileCount > 0, $"extractor reports file count ({xResult.FileCount})");
            CompareTrees(src, extract2, "streaming extract");

            var phases = progress.Reports.Select(p => p.Phase).Distinct().ToList();
            Check(phases.Contains("Decrypting") && phases.Contains("Extracting"),
                "extractor reports decrypt and extract phases");
            var lastExtract = progress.Reports.LastOrDefault(p => p.Phase == "Extracting");
            Check(lastExtract is not null && lastExtract.Total > 0 && lastExtract.Done == lastExtract.Total,
                "extract progress reaches 100%");

            var wrongDest = Path.Combine(root, "extract-ixb-bad");
            var threwWrong = false;
            try { ArchiveExtractor.Extract(ixb, wrongDest, "nope"); }
            catch (System.Security.Cryptography.CryptographicException) { threwWrong = true; }
            catch (InvalidDataException) { threwWrong = true; }
            Check(threwWrong, "extractor rejects wrong password");
            Check(!Directory.Exists(wrongDest), "failed extraction leaves no destination folder");

            var keptPath = Path.Combine(Path.GetDirectoryName(ixb)!, "_full.decrypted.zip");
            if (File.Exists(keptPath)) File.Delete(keptPath);
            var keepResult = ArchiveExtractor.Extract(ixb, Path.Combine(root, "extract-keep"),
                "correct-horse", keepDecryptedZip: true);
            Check(keepResult.KeptZipPath is not null && File.Exists(keepResult.KeptZipPath),
                "keep-decrypted-zip option saves the ZIP");
            if (keepResult.KeptZipPath is not null)
            {
                var reExtract = Path.Combine(root, "extract-keep2");
                ArchiveReader.ExtractAll(keepResult.KeptZipPath, reExtract);
                CompareTrees(src, reExtract, "kept zip re-extract");
                File.Delete(keepResult.KeptZipPath);
            }

            var busyDest = Path.Combine(root, "dest-not-empty");
            Directory.CreateDirectory(busyDest);
            File.WriteAllText(Path.Combine(busyDest, "x.txt"), "x");
            var threwBusy = false;
            try { ArchiveExtractor.Extract(ixb, busyDest, "correct-horse"); }
            catch (InvalidDataException) { threwBusy = true; }
            Check(threwBusy, "extractor refuses a non-empty destination");

            using var preCancelled = new CancellationTokenSource();
            preCancelled.Cancel();
            var cancelDest = Path.Combine(root, "extract-cancelled");
            var threwCancel = false;
            try { ArchiveExtractor.Extract(ixb, cancelDest, "correct-horse", null, preCancelled.Token); }
            catch (OperationCanceledException) { threwCancel = true; }
            Check(threwCancel, "extractor honours cancellation");
            Check(!Directory.Exists(cancelDest), "cancelled extraction leaves no destination folder");

            if (zip is not null)
            {
                var plainExtract = Path.Combine(root, "extract-plain");
                ArchiveExtractor.Extract(zip, plainExtract);
                CompareTrees(src, plainExtract, "extractor plain zip");
            }
        }

        // 6. Mirror syncs and deletes removed files
        var dest2 = Path.Combine(root, "dest2");
        var mirrorTask = new BackupTask
        {
            Name = "T2",
            Sources = new List<string> { src },
            Destination = dest2,
            Type = BackupType.Mirror,
            MirrorDelete = true
        };
        var r6 = engine.Run(mirrorTask);
        Check(r6.Success, $"mirror backup succeeds ({r6.Message})");
        var mirrorDir = Path.Combine(dest2, "T2", "mirror");
        CompareTrees(src, mirrorDir, "mirror");

        File.Delete(Path.Combine(src, "c.txt"));
        var r7 = engine.Run(mirrorTask);
        Check(r7.Success, $"mirror re-run succeeds ({r7.Message})");
        Check(!File.Exists(Path.Combine(mirrorDir, "c.txt")),
            "mirror deleted the file removed from source");
        Check(File.Exists(Path.Combine(mirrorDir, "sub", "b.txt")),
            "mirror kept unchanged files");
        File.WriteAllText(Path.Combine(src, "c.txt"), "CCC2"); // restore for cleanup symmetry

        // 7. Run control: pause blocks, resume completes, stop aborts
        var dest3 = Path.Combine(root, "dest3");
        var ctrlTask = new BackupTask
        {
            Name = "T3",
            Sources = new List<string> { src },
            Destination = dest3,
            Type = BackupType.Full
        };
        var ctrlTaskDir = Path.Combine(dest3, "T3");

        var pausedHandle = new RunHandle();
        pausedHandle.Pause();
        var pausedRun = Task.Run(() => engine.Run(ctrlTask, null, pausedHandle));
        Check(!pausedRun.Wait(700), "paused run stays blocked");
        pausedHandle.Resume();
        Check(pausedRun.Wait(10_000), "resumed run completes");
        Check(pausedRun.Result.Success, $"resumed run succeeded ({pausedRun.Result.Message})");
        pausedHandle.Dispose();

        var dirsBeforeCancel = Directory.GetDirectories(ctrlTaskDir).Length;
        var cancelHandle = new RunHandle();
        cancelHandle.Cancel();
        var cancelled = engine.Run(ctrlTask, null, cancelHandle);
        cancelHandle.Dispose();
        Check(!cancelled.Success && cancelled.Message.Contains("cancel", StringComparison.OrdinalIgnoreCase),
            $"stop aborts the run ({cancelled.Message})");
        Check(Directory.GetDirectories(ctrlTaskDir).Length == dirsBeforeCancel,
            "stopped run leaves no partial dated folder");

        var pauseCancelHandle = new RunHandle();
        pauseCancelHandle.Pause();
        var blockedRun = Task.Run(() => engine.Run(ctrlTask, null, pauseCancelHandle));
        Check(!blockedRun.Wait(700), "second paused run stays blocked");
        pauseCancelHandle.Cancel();
        Check(blockedRun.Wait(5000), "cancel while paused aborts the run");
        Check(!blockedRun.Result.Success &&
              blockedRun.Result.Message.Contains("cancel", StringComparison.OrdinalIgnoreCase),
            $"cancel-while-paused reports cancelled ({blockedRun.Result.Message})");
        pauseCancelHandle.Dispose();

        // 8. General settings: subdirectories, separated backups, archive attributes
        var flatSrc = Path.Combine(root, "flat-src");
        Directory.CreateDirectory(Path.Combine(flatSrc, "nested"));
        File.WriteAllText(Path.Combine(flatSrc, "top.txt"), "TOP");
        File.WriteAllText(Path.Combine(flatSrc, "nested", "deep.txt"), "DEEP");

        var flatDest = Path.Combine(root, "flat-dest");
        Directory.CreateDirectory(flatDest);
        var flatTask = new BackupTask
        {
            Name = "Flat",
            Sources = new List<string> { flatSrc },
            Destination = flatDest,
            Type = BackupType.Full,
            IncludeSubdirs = false
        };
        var flatDir = Path.Combine(flatDest, "Flat");

        var rFlat = engine.Run(flatTask);
        Check(rFlat.Success, $"no-subdir backup succeeds ({rFlat.Message})");
        var flatRun = FindEntry(flatDir, "_full", isFile: false);
        Check(flatRun is not null, "no-subdir run folder created");
        if (flatRun is not null)
        {
            var topOnly = Directory.GetFiles(flatRun, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(flatRun, f)).ToList();
            Check(topOnly.Count == 1 && topOnly[0].Equals("top.txt", StringComparison.OrdinalIgnoreCase),
                $"include-subdirs off skips nested files (got: {string.Join(", ", topOnly)})");
        }

        flatTask.IncludeSubdirs = true;
        engine.Run(flatTask);
        var separatedCount = Directory.GetDirectories(flatDir)
            .Count(d => Path.GetFileName(d).Contains("_full"));
        Check(separatedCount == 2,
            $"separated backups create a new dated folder each run (got {separatedCount})");

        flatTask.SeparatedBackups = false;
        var fixedRun = Path.Combine(flatDir, "backup");
        var rFixed = engine.Run(flatTask);
        Check(rFixed.Success, $"non-separated backup succeeds ({rFixed.Message})");
        Check(Directory.Exists(fixedRun), "non-separated backup writes to a fixed folder");
        Check(File.Exists(Path.Combine(fixedRun, "top.txt")) &&
              File.Exists(Path.Combine(fixedRun, "nested", "deep.txt")),
            "fixed folder contains the full file set");
        var dirsAfterFixed = Directory.GetDirectories(flatDir).Length;
        engine.Run(flatTask);
        Check(Directory.GetDirectories(flatDir).Length == dirsAfterFixed,
            "non-separated rerun does not create another folder");
        flatTask.SeparatedBackups = true;

        // Archive attributes: full run clears the bit, so an incremental run
        // immediately afterwards has nothing to do even after a content change
        // that we simulate by re-setting the bit.
        var arcDest = Path.Combine(root, "arc-dest");
        Directory.CreateDirectory(arcDest);
        var arcTask = new BackupTask
        {
            Name = "Arc",
            Sources = new List<string> { flatSrc },
            Destination = arcDest,
            Type = BackupType.Full,
            UseArchiveAttributes = true
        };
        var arcDir = Path.Combine(arcDest, "Arc");

        var rArcFull = engine.Run(arcTask);
        Check(rArcFull.Success, $"archive-attribute full run succeeds ({rArcFull.Message})");
        var arcTop = Path.Combine(flatSrc, "top.txt");
        var bitCleared = (File.GetAttributes(arcTop) & FileAttributes.Archive) == 0;
        Check(bitCleared, "successful copy clears the archive attribute");

        arcTask.Type = BackupType.Incremental;
        var rArcIncNone = engine.Run(arcTask);
        Check(rArcIncNone.Success && rArcIncNone.FilesCopied == 0,
            $"cleared archive bit means nothing to copy ({rArcIncNone.FilesCopied} copied)");

        File.SetAttributes(arcTop, File.GetAttributes(arcTop) | FileAttributes.Archive);
        var rArcIncOne = engine.Run(arcTask);
        Check(rArcIncOne.Success && rArcIncOne.FilesCopied == 1,
            $"set archive bit forces a copy ({rArcIncOne.FilesCopied} copied)");

        arcTask.UseArchiveAttributes = false;
        File.WriteAllText(Path.Combine(flatSrc, "top.txt"), "TOP-CHANGED");
        var rArcSnapshot = engine.Run(arcTask);
        Check(rArcSnapshot.Success && rArcSnapshot.FilesCopied == 1,
            $"snapshot detection still works with archive attributes off ({rArcSnapshot.FilesCopied} copied)");

        // 9. Schedule evaluator
        var now = new DateTime(2026, 12, 16, 9, 0, 0);
        Check(!ScheduleEvaluator.IsDue(new ScheduleConfig { Mode = ScheduleMode.Manual }, null, now),
            "manual schedule never due");
        Check(ScheduleEvaluator.IsDue(new ScheduleConfig { Mode = ScheduleMode.EveryMinutes, IntervalMinutes = 30 },
                  new DateTime(2026, 12, 16, 8, 15, 0), now),
            "every-minutes due after interval");
        Check(!ScheduleEvaluator.IsDue(new ScheduleConfig { Mode = ScheduleMode.EveryMinutes, IntervalMinutes = 30 },
                  new DateTime(2026, 12, 16, 8, 45, 0), new DateTime(2026, 12, 16, 8, 50, 0)),
            "every-minutes not due before interval");
        Check(ScheduleEvaluator.IsDue(new ScheduleConfig { Mode = ScheduleMode.Daily, DailyTime = "08:00" },
                  null, now),
            "daily due after time when never run");
        Check(!ScheduleEvaluator.IsDue(new ScheduleConfig { Mode = ScheduleMode.Daily, DailyTime = "10:00" },
                   null, now),
            "daily not due before time when never run");
        Check(!ScheduleEvaluator.IsDue(new ScheduleConfig { Mode = ScheduleMode.Daily, DailyTime = "08:00" },
                   new DateTime(2026, 12, 16, 7, 0, 0), now),
            "daily not due twice on same day");
        Check(ScheduleEvaluator.IsDue(new ScheduleConfig { Mode = ScheduleMode.Daily, DailyTime = "08:00" },
                  new DateTime(2026, 12, 15, 8, 0, 0), now),
            "daily due next day after time");

        // 9. Task serialization roundtrip (Group + Enabled survive save/load)
        var jsonOpts = new System.Text.Json.JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = true
        };
        var roundtripSource = new BackupTask
        {
            Name = "Grouped task",
            Group = "Work",
            Enabled = false,
            Sources = new List<string> { src },
            Destination = dest,
            Type = BackupType.Differential,
            Compress = true,
            Encrypt = false
        };
        var roundtripJson = System.Text.Json.JsonSerializer.Serialize(roundtripSource, jsonOpts);
        var roundtrip = System.Text.Json.JsonSerializer.Deserialize<BackupTask>(roundtripJson, jsonOpts)!;
        Check(roundtrip.Group == "Work", $"group survives roundtrip (got '{roundtrip.Group}')");
        Check(!roundtrip.Enabled, "enabled flag survives roundtrip");
        Check(roundtrip.Type == BackupType.Differential, "backup type survives roundtrip");
        Check(roundtrip.Sources.Count == 1 && roundtrip.Sources[0] == src, "sources survive roundtrip");

        var legacyJson =
            "{\"Id\":\"00000000-0000-0000-0000-000000000000\",\"Name\":\"Old task\"," +
            "\"Sources\":[],\"Destination\":\"D:\\\\b\",\"Type\":0," +
            "\"Schedule\":{\"Mode\":0,\"IntervalMinutes\":60,\"IntervalHours\":6,\"DailyTime\":\"02:00\"}," +
            "\"Compress\":false,\"Encrypt\":false,\"Password\":\"\",\"MirrorDelete\":true,\"Enabled\":true}";
        var legacy = System.Text.Json.JsonSerializer.Deserialize<BackupTask>(legacyJson, jsonOpts)!;
        Check(legacy.Group == "", $"pre-Group tasks.json still loads (got '{legacy.Group}')");

        // 10. License keys (offline RSA signing)
        var (privatePem, publicPem) = LicenseIssuer.CreateKeyPair();
        var validator = new LicenseValidator(publicPem);

        var key = LicenseIssuer.Issue(privatePem, "Test User", "test@example.com", 365);
        Check(validator.TryValidate(key, out var licensed, out var keyError),
            $"signed key validates ({keyError})");
        Check(licensed is { Licensee: "Test User", Plan: "Pro" }, "key payload readable");
        Check(licensed is not null &&
              Math.Abs((licensed.ExpiresUtc - licensed.IssuedUtc).TotalDays - 365) < 0.001,
            "key is valid for 365 days");

        var parts = key.Split('.');
        var payloadBytes = Convert.FromBase64String(parts[1]);
        payloadBytes[0] ^= 0xFF;
        var tampered = $"{parts[0]}.{Convert.ToBase64String(payloadBytes)}.{parts[2]}";
        Check(!validator.TryValidate(tampered, out _, out var tamperedError) &&
              tamperedError.Contains("signature", StringComparison.OrdinalIgnoreCase),
            "tampered payload rejected");

        var expiredKey = LicenseIssuer.Issue(privatePem, new LicenseData
        {
            Licensee = "Old Customer",
            IssuedUtc = DateTime.UtcNow.AddDays(-400),
            ExpiresUtc = DateTime.UtcNow.AddDays(-35)
        });
        Check(!validator.TryValidate(expiredKey, out _, out var expiredError) &&
              expiredError.Contains("expired", StringComparison.OrdinalIgnoreCase),
            "expired key rejected");

        var (otherPrivate, _) = LicenseIssuer.CreateKeyPair();
        var foreignKey = LicenseIssuer.Issue(otherPrivate, "Someone Else", "", 365);
        Check(!validator.TryValidate(foreignKey, out _, out _),
            "key from a different issuer rejected");

        Check(!validator.TryValidate("not a key", out _, out _), "garbage key rejected");

        // 11. File extension include / exclude filters
        var fsrc = Path.Combine(root, "fsrc");
        Directory.CreateDirectory(Path.Combine(fsrc, "nested"));
        File.WriteAllText(Path.Combine(fsrc, "doc1.docx"), "D1");
        File.WriteAllText(Path.Combine(fsrc, "doc2.docx"), "D2");
        File.WriteAllText(Path.Combine(fsrc, "note.txt"), "N1");
        File.WriteAllText(Path.Combine(fsrc, "image.png"), "P1");
        File.WriteAllText(Path.Combine(fsrc, "temp.tmp"), "T1");
        File.WriteAllText(Path.Combine(fsrc, "nested", "inner.pdf"), "I1");

        var fdest = Path.Combine(root, "fdest");
        var ftask = new BackupTask
        {
            Name = "F1",
            Sources = new List<string> { fsrc },
            Destination = fdest,
            Type = BackupType.Full
        };
        string FTaskDir() => Path.Combine(fdest, "F1");

        // 11a. Unit: ExtensionFilter parsing and matching
        var docFilter = new ExtensionFilter("docx, *.PDF", "");
        Check(docFilter.HasInclude && !docFilter.HasExclude, "filter parses include list");
        Check(docFilter.Matches(@"C:\x\report.docx"), "include matches .docx");
        Check(docFilter.Matches(@"C:\x\manual.pdf"), "include matches .pdf case-insensitively");
        Check(!docFilter.Matches(@"C:\x\photo.png"), "include rejects non-listed extension");
        Check(!docFilter.Matches(@"C:\x\fake.docx.tmp"), "suffix match does not fire mid-name");
        Check(new ExtensionFilter("", "tmp").Matches(@"C:\x\ok.txt"), "empty include accepts everything");
        Check(!new ExtensionFilter("", ".tmp").Matches(@"C:\x\a.TMP"), "exclude is case-insensitive");
        Check(!new ExtensionFilter("txt", "txt").Matches(@"C:\x\a.txt"), "exclusion wins over inclusion");
        Check(ExtensionFilter.Normalize("*.tar.gz") == ".tar.gz", "multi-part extension kept");
        Check(ExtensionFilter.Normalize("*.*") is null && ExtensionFilter.Normalize("*") is null,
            "wildcard-only tokens are dropped");
        Check(ExtensionFilter.Normalize("c:/bad/path") is null, "path-like tokens are dropped");
        Check(ExtensionFilter.ParseEntries("txt, .txt; *.txt  docx")
                  .SequenceEqual(new[] { ".txt", ".docx" }),
            "ParseEntries normalizes and de-duplicates");

        // 11b. Engine: include list restricts the copied set
        ftask.IncludeExtensions = "docx; pdf";
        var fr1 = engine.Run(ftask);
        Check(fr1.Success, $"include-filtered backup succeeds ({fr1.Message})");
        var frun = FindEntry(FTaskDir(), "_full", isFile: false);
        if (frun is not null)
        {
            var names = Directory.GetFiles(frun, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(frun, f))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            Check(names.SetEquals(new[] { "doc1.docx", "doc2.docx", Path.Combine("nested", "inner.pdf") }),
                $"include list copies only listed extensions (got: {string.Join(", ", names)})");
            Check(fr1.FilesCopied == 3, $"copied count honours include filter (got {fr1.FilesCopied})");
        }
        else
        {
            Check(false, "include-filtered run folder created");
        }

        // 11c. Engine: exclude list removes files even when include is empty
        ftask.IncludeExtensions = "";
        ftask.ExcludeExtensions = "*.docx; tmp";
        var fr2 = engine.Run(ftask);
        Check(fr2.Success, $"exclude-filtered backup succeeds ({fr2.Message})");
        // Two separated runs exist now; dated folder names sort chronologically.
        var frun2 = Directory.Exists(FTaskDir())
            ? Directory.GetDirectories(FTaskDir()).OrderBy(d => Path.GetFileName(d), StringComparer.Ordinal)
                .LastOrDefault(d => Path.GetFileName(d).Contains("_full", StringComparison.OrdinalIgnoreCase))
            : null;
        if (frun2 is not null)
        {
            var names = Directory.GetFiles(frun2, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(frun2, f))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            Check(names.SetEquals(new[] { "note.txt", "image.png", Path.Combine("nested", "inner.pdf") }),
                $"exclude list skips listed extensions (got: {string.Join(", ", names)})");
        }
        else
        {
            Check(false, "exclude-filtered run folder created");
        }

        // 11d. Filters persist through task serialization
        ftask.IncludeExtensions = ".docx;.pdf";
        ftask.ExcludeExtensions = ".tmp";
        var fjson = System.Text.Json.JsonSerializer.Serialize(ftask, jsonOpts);
        var frt = System.Text.Json.JsonSerializer.Deserialize<BackupTask>(fjson, jsonOpts)!;
        Check(frt.IncludeExtensions == ".docx;.pdf" && frt.ExcludeExtensions == ".tmp",
            $"extension lists survive roundtrip (got '{frt.IncludeExtensions}' / '{frt.ExcludeExtensions}')");

        // 12. Progress reporting (0 -> 100, monotonic, correct totals)
        var reports = new List<BackupProgress>();
        var ptask = new BackupTask
        {
            Name = "P1",
            Sources = new List<string> { fsrc },
            Destination = Path.Combine(root, "pdest"),
            Type = BackupType.Full
        };
        var pr = engine.Run(ptask, progress: reports.Add);
        Check(pr.Success, $"progress-tracked backup succeeds ({pr.Message})");
        Check(reports.Count > 0, $"progress was reported ({reports.Count} event(s))");
        if (reports.Count > 0)
        {
            Check(reports[0].Percent == 0, $"first report is 0% (got {reports[0].Percent}%)");
            Check(reports[^1].Percent == 100, $"last report is 100% (got {reports[^1].Percent}%)");
            Check(reports.Zip(reports.Skip(1)).All(p => p.First.Percent <= p.Second.Percent),
                "percent never goes backwards");
            Check(reports[^1].FilesTotal == 6 && reports[^1].FilesDone == 6,
                $"file counts are correct (got {reports[^1].FilesDone}/{reports[^1].FilesTotal})");
            Check(reports[^1].BytesTotal > 0 && reports[^1].BytesDone == reports[^1].BytesTotal,
                $"byte counts are correct (got {reports[^1].BytesDone}/{reports[^1].BytesTotal})");
        }

        // 12b. A run with nothing to copy still reports 100%
        var idle = new List<BackupProgress>();
        ptask.Type = BackupType.Incremental; // nothing changed since the full run
        var pr2 = engine.Run(ptask, progress: idle.Add);
        Check(pr2.Success && pr2.FilesCopied == 0, "second run copies nothing");
        Check(idle.Count == 0 || idle[^1].Percent == 100,
            $"no-op run still ends at 100% (got {(idle.Count == 0 ? "none" : idle[^1].Percent + "%")})");

        // 13. Copy speed reporting and the per-task speed cap
        var bigDir = Path.Combine(root, "bigsrc");
        Directory.CreateDirectory(bigDir);
        var payload = new byte[768 * 1024];
        new Random(1234).NextBytes(payload);
        File.WriteAllBytes(Path.Combine(bigDir, "payload.bin"), payload);

        var speedReports = new List<BackupProgress>();
        var speedLog = new List<string>();
        var speedTask = new BackupTask
        {
            Name = "SpeedTest",
            Sources = new List<string> { bigDir },
            Destination = Path.Combine(root, "speeddest"),
            Type = BackupType.Full,
            MaxSpeedKBps = 1024 // 768 KB at 1024 KB/s => at least ~0.75 s
        };
        var throttleWatch = System.Diagnostics.Stopwatch.StartNew();
        var sres = engine.Run(speedTask, speedLog.Add, progress: speedReports.Add);
        throttleWatch.Stop();

        Check(sres.Success, $"throttled backup succeeds ({sres.Message})");
        Check(throttleWatch.ElapsedMilliseconds >= 600,
            $"speed cap really throttles (768 KB at 1024 KB/s took {throttleWatch.ElapsedMilliseconds} ms)");
        Check(speedReports.Any(p => p.BytesPerSecond > 0),
            $"live copy speed was reported (max {speedReports.Max(p => p.BytesPerSecond)} B/s)");
        Check(speedLog.Any(l => l.StartsWith("Speed limit:")),
            "speed limit announced in the log");
        Check(speedLog.Any(l => l.Contains("Progress") && l.Contains("/s")),
            "percentage+speed lines written to the log");
        Check(sres.Message.Contains("avg"),
            $"completion message carries the average speed ({sres.Message})");

        // Speed cap survives a save/load round-trip like every other setting.
        var sjson = System.Text.Json.JsonSerializer.Serialize(speedTask, jsonOpts);
        var srt = System.Text.Json.JsonSerializer.Deserialize<BackupTask>(sjson, jsonOpts)!;
        Check(srt.MaxSpeedKBps == 1024,
            $"speed cap survives roundtrip (got {srt.MaxSpeedKBps})");

        // An unthrottled run of the same data must finish much faster.
        speedTask.MaxSpeedKBps = 0;
        var fastWatch = System.Diagnostics.Stopwatch.StartNew();
        var fres = engine.Run(speedTask, null, progress: null);
        fastWatch.Stop();
        Check(fres.Success && fastWatch.ElapsedMilliseconds < throttleWatch.ElapsedMilliseconds,
            $"unthrottled copy is faster ({fastWatch.ElapsedMilliseconds} ms vs {throttleWatch.ElapsedMilliseconds} ms)");

        // 14. Clone — independent copy with a fresh Id
        var cloneSrc = Path.Combine(root, "clonesrc");
        Directory.CreateDirectory(cloneSrc);
        File.WriteAllText(Path.Combine(cloneSrc, "k.txt"), "KKK");

        var original = new BackupTask
        {
            Name = "CloneMe",
            Sources = new List<string> { cloneSrc },
            Destination = Path.Combine(root, "clonedest"),
            Type = BackupType.Full,
            Compress = true,
            Group = "Work",
            IncludeExtensions = ".txt",
            Schedule = new ScheduleConfig { Mode = ScheduleMode.EveryHours, IntervalHours = 3 }
        };
        var c1 = original.Clone();
        Check(c1.Id != original.Id, "clone gets a fresh Id");
        Check(!ReferenceEquals(c1.Sources, original.Sources) &&
              !ReferenceEquals(c1.Schedule, original.Schedule),
            "clone deep-copies the sources list and the schedule");
        c1.Sources.Add(Path.Combine(root, "nowhere"));
        c1.Schedule.IntervalHours = 9;
        Check(original.Sources.Count == 1 && original.Schedule.IntervalHours == 3,
            "editing the clone leaves the original untouched");
        Check(c1.Name == original.Name && c1.Group == "Work" && c1.Compress &&
              c1.IncludeExtensions == ".txt" && c1.Type == BackupType.Full,
            "clone copies every setting");

        // 14b. Check Data — plain folder backup
        var ctask = new BackupTask
        {
            Name = "CheckFolder",
            Sources = new List<string> { cloneSrc },
            Destination = Path.Combine(root, "checkdest"),
            Type = BackupType.Full
        };
        string CheckDir() => Path.Combine(root, "checkdest", "CheckFolder");

        var cb1 = engine.Run(ctask);
        Check(cb1.Success, $"check-scenario backup succeeds ({cb1.Message})");
        var v1 = DataChecker.Check(ctask);
        Check(v1.Success && v1.Present == v1.Expected && v1.Expected == 1,
            $"healthy backup verifies clean ({v1.Message})");
        Check(v1.PendingChanges == 0,
            $"no pending changes right after a run (got {v1.PendingChanges})");

        // Delete a real backed-up file — only look inside the dated run folders,
        // never at the task-dir root, where state.json lives.
        var victim = Directory.GetDirectories(CheckDir())
            .SelectMany(d => Directory.GetFiles(d, "*", SearchOption.AllDirectories))
            .First();
        File.Delete(victim);
        var v2 = DataChecker.Check(ctask);
        Check(!v2.Success && v2.Missing == 1,
            $"deleting a destination file is detected (missing={v2.Missing}, success={v2.Success})");

        File.WriteAllText(Path.Combine(cloneSrc, "k.txt"), "KKK2"); // changed source
        File.WriteAllText(Path.Combine(cloneSrc, "new.txt"), "NEW"); // brand-new source
        var v3 = DataChecker.Check(ctask);
        Check(v3.PendingChanges == 2,
            $"changed + new source files are counted as pending (got {v3.PendingChanges})");

        var cb2 = engine.Run(ctask); // re-run repairs the destination
        Check(cb2.Success && cb2.FilesCopied == 2,
            $"re-run copies the 2 changed files (got {cb2.FilesCopied})");
        var v4 = DataChecker.Check(ctask);
        Check(v4.Success && v4.PendingChanges == 0,
            $"destination verifies clean again ({v4.Message})");

        // 14c. Check Data — ZIP archive
        var ztask = ctask.Clone();
        ztask.Name = "CheckZip";
        ztask.Compress = true;
        var zb = engine.Run(ztask);
        Check(zb.Success, $"zip check-scenario backup succeeds ({zb.Message})");
        var vz = DataChecker.Check(ztask);
        Check(vz.Success && vz.Present == vz.Expected,
            $"zip archive verifies clean ({vz.Message})");

        var zzip = FindEntry(Path.Combine(root, "checkdest", "CheckZip"), "_full.zip", isFile: true);
        Check(zzip is not null, "zip archive located for tamper test");
        if (zzip is not null)
        {
            File.Delete(zzip);
            var vz2 = DataChecker.Check(ztask);
            Check(!vz2.Success && vz2.Errors >= 1,
                $"a missing archive is reported as an error (errors={vz2.Errors}, success={vz2.Success})");
        }

        // 14d. Check Data — encrypted .ixb (decrypt-to-temp path)
        var etask = ctask.Clone();
        etask.Name = "CheckIxb";
        etask.Encrypt = true;
        etask.Password = "check-pass";
        var eb = engine.Run(etask);
        Check(eb.Success, $"encrypted check-scenario backup succeeds ({eb.Message})");
        var ve = DataChecker.Check(etask);
        Check(ve.Success && ve.Present == ve.Expected,
            $"encrypted .ixb verifies clean after decrypting ({ve.Message})");

        // Wrong password must fail loudly instead of verifying nothing.
        etask.Password = "wrong-pass";
        var ve2 = DataChecker.Check(etask);
        Check(!ve2.Success && ve2.Errors >= 1,
            $"wrong password is reported as an error (errors={ve2.Errors})");

        // 15. Destination self-healing: files removed from the destination by
        //     something other than the app (cloud-sync cleanup, manual delete)
        //     must be copied again even though the snapshot says "unchanged".
        var hsrc = Path.Combine(root, "healsrc");
        Directory.CreateDirectory(hsrc);
        File.WriteAllText(Path.Combine(hsrc, "one.txt"), "ONE");
        File.WriteAllText(Path.Combine(hsrc, "two.txt"), "TWO");
        var htask = new BackupTask
        {
            Name = "HealFixed",
            Sources = new List<string> { hsrc },
            Destination = Path.Combine(root, "healdest"),
            Type = BackupType.Incremental,
            SeparatedBackups = false
        };
        string HealDir() => Path.Combine(root, "healdest", "HealFixed", "backup");

        var hr1 = engine.Run(htask);
        Check(hr1.Success && hr1.FilesCopied == 2,
            $"heal scenario initial run copies both files (got {hr1.FilesCopied})");

        File.Delete(Path.Combine(HealDir(), "one.txt"));
        var hr2 = engine.Run(htask);
        Check(hr2.Success && hr2.FilesCopied == 1,
            $"file missing from the destination is copied again (got {hr2.FilesCopied})");
        Check(File.Exists(Path.Combine(HealDir(), "one.txt")), "deleted destination file is restored");

        // A truncated copy is just as gone as a missing one.
        File.WriteAllText(Path.Combine(HealDir(), "two.txt"), "T");
        var hr3 = engine.Run(htask);
        Check(hr3.Success && hr3.FilesCopied == 1,
            $"wrong-size destination file is copied again (got {hr3.FilesCopied})");
        Check(new FileInfo(Path.Combine(HealDir(), "two.txt")).Length == 3,
            "damaged destination file is repaired to full size");

        // The emptied-destination case that OneDrive produced on the live task.
        foreach (var f in Directory.GetFiles(HealDir()))
            File.Delete(f);
        var hr4 = engine.Run(htask);
        Check(hr4.Success && hr4.FilesCopied == 2,
            $"emptied destination re-copies every file (got {hr4.FilesCopied})");
        var healCheck = DataChecker.Check(htask);
        Check(healCheck.Success && healCheck.PendingChanges == 0,
            $"restored destination verifies clean ({healCheck.Message})");

        // An intact destination must still skip everything — no behaviour change.
        var hr5 = engine.Run(htask);
        Check(hr5.Success && hr5.FilesCopied == 0,
            $"healthy destination still skips unchanged files (got {hr5.FilesCopied})");

        // 15b. Separated differential: a file missing from the dated history is
        //      restored into the new run folder alongside the changed file.
        var stask = new BackupTask
        {
            Name = "HealSep",
            Sources = new List<string> { hsrc },
            Destination = Path.Combine(root, "healsep"),
            Type = BackupType.Differential,
            SeparatedBackups = true
        };
        var sr1 = engine.Run(stask);
        Check(sr1.Success && sr1.FilesCopied == 2,
            $"separated differential baseline run (got {sr1.FilesCopied})");
        var firstRunDir = Directory.GetDirectories(Path.Combine(root, "healsep", "HealSep")).First();
        File.Delete(Path.Combine(firstRunDir, "one.txt")); // wipe it from history
        File.WriteAllText(Path.Combine(hsrc, "two.txt"), "TWO2"); // and change the source
        var sr2 = engine.Run(stask);
        Check(sr2.Success && sr2.FilesCopied == 2,
            $"separated differential restores the lost file and copies the changed one (got {sr2.FilesCopied})");
        var sepCheck = DataChecker.Check(stask);
        Check(sepCheck.Success,
            $"separated history verifies clean after healing ({sepCheck.Message})");

        // 16. Update channel: version compare, GitHub release parsing,
        //     download verification and the exe swap.
        Check(GitHubUpdater.TryParseVersion("v1.2.0", out var uv) &&
              uv.Major == 1 && uv.Minor == 2 && uv.Build == 0,
            "release tag v1.2.0 parses");
        Check(!GitHubUpdater.TryParseVersion("not-a-version", out _),
            "garbage tag is rejected");
        Check(GitHubUpdater.IsNewer("v1.1.1", new Version(1, 1, 0)),
            "1.1.1 is newer than 1.1.0");
        Check(!GitHubUpdater.IsNewer("v1.1.0", new Version(1, 1, 0)),
            "same version is not an update");
        Check(!GitHubUpdater.IsNewer("v1.0.0", new Version(1, 1, 0)),
            "older version is not an update");
        Check(GitHubUpdater.IsNewer("v1.10.0", new Version(1, 9, 9)),
            "version compare is numeric (1.10 > 1.9)");
        Check(GitHubUpdater.IsNewer("2.0.0-beta", new Version(1, 9, 9)),
            "prerelease suffix is stripped");

        var releaseJson = """
            {
              "tag_name": "v1.2.0",
              "name": "IX Auto Backup v1.2.0",
              "body": "Fixes differential backups.",
              "published_at": "2026-12-24T10:00:00Z",
              "assets": [
                { "name": "IXAutoBackup-portable-x64.zip", "browser_download_url": "https://x/p.zip", "size": 10, "digest": null },
                { "name": "IXAutoBackup-x64.exe", "browser_download_url": "https://x/IXAutoBackup-x64.exe", "size": 12345, "digest": "sha256:ABCDEF" },
                { "name": "IXAutoBackup-x86.exe", "browser_download_url": "https://x/IXAutoBackup-x86.exe", "size": 999, "digest": null }
              ]
            }
            """;
        var upd = GitHubUpdater.ParseRelease(releaseJson, "x64", new Version(1, 1, 0));
        Check(upd is not null && upd.Version == new Version(1, 2, 0),
            "release payload parses to the right version");
        Check(upd is not null && upd.AssetName == "IXAutoBackup-x64.exe" && upd.AssetSize == 12345,
            "x64 asset is selected with its size");
        Check(upd is not null && upd.Sha256 == "abcdef",
            "sha256 digest is extracted");
        Check(upd is not null && upd.Notes.Contains("differential"),
            "release notes are captured");
        Check(GitHubUpdater.ParseRelease(releaseJson, "x64", new Version(9, 9, 9)) is null,
            "a newer installed version reports no update");
        var upd86 = GitHubUpdater.ParseRelease(releaseJson, "x86", new Version(1, 1, 0));
        Check(upd86 is not null && upd86.AssetName == "IXAutoBackup-x86.exe",
            "x86 machine gets the x86 asset");
        var updMissing = GitHubUpdater.ParseRelease(
            """{ "tag_name": "v9.9.9", "body": "", "assets": [] }""", "x64", new Version(1, 1, 0));
        Check(updMissing is not null && updMissing.DownloadUrl == "",
            "newer release without the arch asset still reports (empty URL)");

        // Download verification: size, SHA-256 digest and PE header.
        var dlDir = Path.Combine(root, "update");
        Directory.CreateDirectory(dlDir);
        var dlFile = Path.Combine(dlDir, "dl.exe");
        File.WriteAllBytes(dlFile, new byte[] { (byte)'M', (byte)'Z', 1, 2, 3 });
        var goodInfo = new UpdateInfo
        {
            AssetSize = 5,
            Sha256 = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(dlFile)))
                .ToLowerInvariant()
        };
        var verifyOk = true;
        try { UpdateInstaller.Verify(dlFile, goodInfo); }
        catch { verifyOk = false; }
        Check(verifyOk, "correct download passes verification");

        var badSize = false;
        try { UpdateInstaller.Verify(dlFile, new UpdateInfo { AssetSize = 999 }); }
        catch (InvalidDataException) { badSize = true; }
        Check(badSize, "wrong size must fail");

        var badHash = false;
        try { UpdateInstaller.Verify(dlFile, new UpdateInfo { Sha256 = new string('0', 64) }); }
        catch (InvalidDataException) { badHash = true; }
        Check(badHash, "wrong sha256 must fail");

        var notExe = Path.Combine(dlDir, "notexe.txt");
        File.WriteAllText(notExe, "hello");
        var badPe = false;
        try { UpdateInstaller.Verify(notExe, new UpdateInfo()); }
        catch (InvalidDataException) { badPe = true; }
        Check(badPe, "non-executable file must fail");

        // Swap: the running exe is renamed to .old, the new binary takes its place.
        var fakeExe = Path.Combine(dlDir, "IXAutoBackup.exe");
        File.WriteAllText(fakeExe, "OLD-BINARY");
        var staged = Path.Combine(dlDir, "staged.exe");
        File.WriteAllBytes(staged, new byte[] { (byte)'M', (byte)'Z', 9, 9 });
        Check(UpdateInstaller.SwapIn(staged, fakeExe), "update swap succeeds");
        Check(File.ReadAllBytes(fakeExe).SequenceEqual(new byte[] { (byte)'M', (byte)'Z', 9, 9 }),
            "new binary is in place after the swap");
        Check(File.Exists(fakeExe + ".old") && File.ReadAllText(fakeExe + ".old") == "OLD-BINARY",
            "old binary is kept as .old while running");
        UpdateInstaller.CleanupPreviousUpdate(fakeExe);
        Check(!File.Exists(fakeExe + ".old"), ".old file is cleaned up on the next start");
    }

    /// <summary>
    /// One-shot end-to-end check against the live GitHub release: finds the
    /// update as if installed v1.0.0, downloads the real asset and verifies it.
    /// </summary>
    private static int RunLiveUpdateCheck()
    {
        try
        {
            Console.WriteLine($"checking {GitHubUpdater.LatestReleaseApiUrl} as v1.0.0 ...");
            var info = GitHubUpdater.CheckAsync(current: new Version(1, 0, 0))
                .GetAwaiter().GetResult();
            Check(info is not null, "live: GitHub reports a newer release");
            if (info is not null)
            {
                Console.WriteLine($"INFO  latest=v{info.Version} asset={info.AssetName} " +
                                  $"size={info.AssetSize} " +
                                  $"sha256={(info.Sha256 is null ? "not published" : "published")}");
                Check(info.AssetName == $"IXAutoBackup-{GitHubUpdater.CurrentArch()}.exe",
                    $"live: asset matches this architecture ({info.AssetName})");
                Check(info.DownloadUrl.StartsWith("https://", StringComparison.Ordinal),
                    "live: download URL is https");
                var path = UpdateInstaller.DownloadAsync(info, m => Console.WriteLine("INFO  " + m))
                    .GetAwaiter().GetResult();
                Check(File.Exists(path) && new FileInfo(path).Length == info.AssetSize,
                    $"live: download verified ({new FileInfo(path).Length} bytes)");
                try { File.Delete(path); } catch { /* temp file */ }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("FAIL  live update check: " + ex);
            _failures++;
        }
        Console.WriteLine();
        Console.WriteLine(_failures == 0 ? "ALL TESTS PASSED" : $"{_failures} TEST(S) FAILED");
        return _failures == 0 ? 0 : 1;
    }

    private static string? FindEntry(string taskDir, string suffix, bool isFile)
    {
        if (isFile)
            return Directory.Exists(taskDir)
                ? Directory.GetFiles(taskDir).FirstOrDefault(f =>
                    Path.GetFileName(f).Contains(suffix, StringComparison.OrdinalIgnoreCase))
                : null;
        return Directory.Exists(taskDir)
            ? Directory.GetDirectories(taskDir).FirstOrDefault(d =>
                Path.GetFileName(d).Contains(suffix, StringComparison.OrdinalIgnoreCase))
            : null;
    }

    private static void CompareTrees(string expectedRoot, string actualRoot, string label)
    {
        Check(Directory.Exists(actualRoot), $"{label}: destination exists");
        if (!Directory.Exists(actualRoot))
            return;

        var expected = Directory.GetFiles(expectedRoot, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(expectedRoot, f))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var actual = Directory.GetFiles(actualRoot, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(actualRoot, f))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        Check(expected.SetEquals(actual),
            $"{label}: file sets match (expected [{string.Join(", ", expected)}], got [{string.Join(", ", actual)}])");

        foreach (var rel in expected.Intersect(actual, StringComparer.OrdinalIgnoreCase))
        {
            var a = File.ReadAllBytes(Path.Combine(expectedRoot, rel));
            var b = File.ReadAllBytes(Path.Combine(actualRoot, rel));
            Check(a.SequenceEqual(b), $"{label}: content matches for {rel}");
        }
    }

    private static void Check(bool condition, string what)
    {
        Console.WriteLine((condition ? "PASS  " : "FAIL  ") + what);
        if (!condition)
            _failures++;
    }

    /// <summary>
    /// Synchronous IProgress sink: Progress&lt;T&gt; posts to the thread pool, which would
    /// race the assertions in a console harness.
    /// </summary>
    private sealed class SyncProgress : IProgress<ExtractProgress>
    {
        public List<ExtractProgress> Reports { get; } = new();

        public void Report(ExtractProgress value) => Reports.Add(value);
    }
}
