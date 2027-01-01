using System.Globalization;
using System.Text;
using IXAutoBackup.Core.Engine;
using IXAutoBackup.Core.Models;
using IXAutoBackup.Core.Remote;
using IXAutoBackup.Core.Util;
using IXAutoBackup.Core.Verification;

namespace IXAutoBackup.Core.Reporting;

/// <summary>
/// Writes a report for every finished run — HTML for humans (opened in the
/// browser, same light theme as the app) and/or CSV for spreadsheets and
/// monitoring. Reports land in <c>&lt;task folder&gt;\reports\</c> next to the
/// backup data and include the verification and remote-upload outcomes when
/// those ran as part of the run.
/// </summary>
public static class RunReport
{
    /// <summary>
    /// Writes the report files and returns their paths (html first, then csv).
    /// Never throws — a broken report must not fail a good backup.
    /// </summary>
    public static List<string> Write(BackupTask task, BackupResult result,
        DataCheckResult? check, UploadResult? upload, string reportDir, Action<string>? log = null)
    {
        var written = new List<string>();
        try
        {
            if (task.Report is ReportFormat.None)
                return written; // no format chosen: no folder either
            Directory.CreateDirectory(reportDir);
            var stamp = result.StartedUtc.ToLocalTime().ToString("yyyyMMdd_HHmmss");
            var baseName = $"{stamp}_{task.Type.ToString().ToLowerInvariant()}";

            if (task.Report is ReportFormat.Html or ReportFormat.Both)
            {
                // Unique BEFORE the extension: two runs in the same second must
                // not overwrite, and the file must still end in .html.
                var path = UniqueReportPath(reportDir, baseName, ".html");
                File.WriteAllText(path, BuildHtml(task, result, check, upload));
                written.Add(path);
            }
            if (task.Report is ReportFormat.Csv or ReportFormat.Both)
            {
                var path = UniqueReportPath(reportDir, baseName, ".csv");
                File.WriteAllText(path, BuildCsv(task, result, check, upload), Encoding.UTF8);
                written.Add(path);
            }

            if (written.Count > 0)
                log?.Invoke($"Report written: {Path.GetFileName(written[0])}" +
                            (written.Count > 1 ? $" + {Path.GetFileName(written[1])}" : ""));
        }
        catch (Exception ex)
        {
            log?.Invoke($"Report could not be written: {ex.Message}");
        }
        return written;
    }

    /// <summary>report-name + extension, suffixed _1, _2 … on a collision.</summary>
    private static string UniqueReportPath(string dir, string baseName, string ext)
    {
        var candidate = Path.Combine(dir, baseName + ext);
        if (!File.Exists(candidate))
            return candidate;
        for (var i = 1; ; i++)
        {
            candidate = Path.Combine(dir, $"{baseName}_{i}{ext}");
            if (!File.Exists(candidate))
                return candidate;
        }
    }

    // ===================== HTML =====================

    private static string BuildHtml(BackupTask task, BackupResult result,
        DataCheckResult? check, UploadResult? upload)
    {
        var ok = result.Success;
        var started = result.StartedUtc.ToLocalTime();
        var avg = result.Duration.TotalSeconds > 0
            ? PathUtil.FormatBytes((long)(result.BytesCopied / result.Duration.TotalSeconds)) + "/s"
            : "n/a";

        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"en\"><head><meta charset=\"utf-8\">");
        sb.AppendLine($"<title>IX Auto Backup — {Esc(task.Name)}</title>");
        sb.AppendLine("<style>");
        sb.AppendLine("body{font-family:'Segoe UI',Arial,sans-serif;margin:0;background:#F5F6F8;color:#0B0B0C}");
        sb.AppendLine(".wrap{max-width:860px;margin:24px auto;background:#fff;border:1px solid #E3E6EB;border-radius:10px;overflow:hidden}");
        sb.AppendLine(".head{padding:20px 26px;background:linear-gradient(135deg,#FFFFFF,#EDEFF3);border-bottom:1px solid #E3E6EB;position:relative}");
        sb.AppendLine(".head:before{content:'';position:absolute;left:0;top:0;bottom:0;width:5px;background:#F04A4A}");
        sb.AppendLine("h1{margin:0;font-size:20px;font-weight:600}");
        sb.AppendLine(".sub{color:#5C6470;font-size:12px;letter-spacing:.12em;margin-top:5px}");
        sb.AppendLine(".badge{float:right;padding:5px 14px;border-radius:20px;font-weight:700;font-size:13px;" +
                      (ok ? "background:#E4F5E9;color:#137A3B" : "background:#FDE7E7;color:#B42318") + "}");
        sb.AppendLine("h2{font-size:12px;letter-spacing:.1em;color:#5C6470;margin:26px 26px 10px;text-transform:uppercase}");
        sb.AppendLine("table{width:calc(100% - 52px);margin:0 26px;border-collapse:collapse;font-size:14px}");
        sb.AppendLine("td{padding:9px 12px;border-bottom:1px solid #EEF0F4;vertical-align:top}");
        sb.AppendLine("td:first-child{color:#5C6470;width:220px}");
        sb.AppendLine(".num{font-variant-numeric:tabular-nums}");
        sb.AppendLine(".bad{color:#B42318;font-weight:600}");
        sb.AppendLine(".ok{color:#137A3B;font-weight:600}");
        sb.AppendLine("ul{margin:0 26px 6px;padding-left:20px;font-size:13px;color:#B42318}");
        sb.AppendLine(".foot{padding:16px 26px;color:#8A919C;font-size:12px;border-top:1px solid #EEF0F4;margin-top:24px}");
        sb.AppendLine(".msg{margin:0 26px;padding:12px 14px;background:#F7F8FA;border:1px solid #EEF0F4;border-radius:6px;font-size:13.5px}");
        sb.AppendLine("</style></head><body><div class=\"wrap\">");

        sb.AppendLine("<div class=\"head\"><span class=\"badge\">" + (ok ? "SUCCESS" : "FAILED") + "</span>");
        sb.AppendLine($"<h1>{Esc(task.Name)}</h1>");
        sb.AppendLine("<div class=\"sub\">IX AUTO BACKUP · RUN REPORT</div></div>");

        sb.AppendLine("<h2>Run</h2><table>");
        Row(sb, "Backup type", task.Type.ToString());
        Row(sb, "Started", started.ToString("yyyy-MM-dd HH:mm:ss") + " (local time)");
        Row(sb, "Duration", result.Duration.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s");
        Row(sb, "Average speed", avg, numeric: true);
        Row(sb, "Output", result.OutputPath);
        sb.AppendLine("</table>");

        sb.AppendLine("<h2>Files</h2><table>");
        Row(sb, "Backed up", result.FilesCopied.ToString("N0"), numeric: true,
            className: result.FilesCopied > 0 ? null : "");
        Row(sb, "Unchanged (skipped)", result.FilesSkipped.ToString("N0"), numeric: true);
        Row(sb, "Errors", result.Errors.ToString("N0"), numeric: true,
            className: result.Errors > 0 ? "bad" : "ok");
        Row(sb, "Data written", PathUtil.FormatBytes(result.BytesCopied), numeric: true);
        if (result.FailedFiles.Count > 0)
            Row(sb, "Failed files", result.FailedFiles.Count.ToString("N0"), numeric: true, className: "bad");
        sb.AppendLine("</table>");

        if (result.FailedFiles.Count > 0)
        {
            sb.AppendLine("<h2>Failed files</h2><ul>");
            foreach (var f in result.FailedFiles.Take(50))
                sb.AppendLine($"<li>{Esc(f)}</li>");
            if (result.FailedFiles.Count > 50)
                sb.AppendLine($"<li>… and {result.FailedFiles.Count - 50} more</li>");
            sb.AppendLine("</ul>");
        }

        sb.AppendLine($"<div class=\"msg\">{Esc(result.Message)}</div>");

        if (check is not null)
        {
            sb.AppendLine("<h2>Verification (Check Data)</h2><table>");
            Row(sb, "Result", check.Success ? "OK" : "PROBLEM",
                className: check.Success ? "ok" : "bad");
            Row(sb, "Verified", $"{check.Present:N0} of {check.Expected:N0} file(s)", numeric: true);
            Row(sb, "Missing / wrong size",
                $"{check.Missing:N0} / {check.SizeMismatch:N0}", numeric: true,
                className: check.Missing + check.SizeMismatch > 0 ? "bad" : null);
            Row(sb, "Unreadable archives", check.Errors.ToString("N0"), numeric: true,
                className: check.Errors > 0 ? "bad" : null);
            if (check.PendingChanges > 0)
                Row(sb, "Changed since last run", check.PendingChanges.ToString("N0"), numeric: true);
            sb.AppendLine("</table>");
            if (check.Problems.Count > 0)
            {
                sb.AppendLine("<h2>Verification problems</h2><ul>");
                foreach (var p in check.Problems.Take(50))
                    sb.AppendLine($"<li>{Esc(p)}</li>");
                sb.AppendLine("</ul>");
            }
        }

        if (upload is not null)
        {
            sb.AppendLine("<h2>Remote upload</h2><table>");
            Row(sb, "Result", upload.Success ? "Uploaded" : "FAILED",
                className: upload.Success ? "ok" : "bad");
            Row(sb, "Files uploaded", upload.FilesUploaded.ToString("N0"), numeric: true);
            if (upload.FilesSkipped > 0)
                Row(sb, "Already on remote", upload.FilesSkipped.ToString("N0"), numeric: true);
            Row(sb, "Data uploaded", PathUtil.FormatBytes(upload.BytesUploaded), numeric: true);
            sb.AppendLine("</table>");
            if (upload.Problems.Count > 0)
            {
                sb.AppendLine("<h2>Upload problems</h2><ul>");
                foreach (var p in upload.Problems.Take(50))
                    sb.AppendLine($"<li>{Esc(p)}</li>");
                sb.AppendLine("</ul>");
            }
        }

        sb.AppendLine($"<div class=\"foot\">Generated {DateTime.Now:yyyy-MM-dd HH:mm:ss} · " +
                      "IX Auto Backup · ixsystems.in</div>");
        sb.AppendLine("</div></body></html>");
        return sb.ToString();
    }

    private static void Row(StringBuilder sb, string label, string value,
        bool numeric = false, string? className = null)
    {
        sb.AppendLine("<tr>" +
                      $"<td>{Esc(label)}</td>" +
                      $"<td class=\"{(numeric ? "num" : "")} {(className ?? "")}\">{Esc(value)}</td>" +
                      "</tr>");
    }

    // ===================== CSV =================

    private static string BuildCsv(BackupTask task, BackupResult result,
        DataCheckResult? check, UploadResult? upload)
    {
        var header = string.Join(",",
            "Task", "Type", "StartedUtc", "DurationSeconds", "Success",
            "FilesCopied", "FilesSkipped", "Errors", "BytesCopied", "AvgBytesPerSecond",
            "OutputPath", "Message",
            "VerifySuccess", "VerifyPresent", "VerifyExpected", "VerifyMissing",
            "VerifySizeMismatch", "VerifyErrors",
            "UploadSuccess", "UploadFiles", "UploadBytes",
            "FailedFiles");

        var avg = result.Duration.TotalSeconds > 0
            ? (long)(result.BytesCopied / result.Duration.TotalSeconds)
            : 0;

        var verifySuccess = check is null ? "" : check.Success ? "true" : "false";
        var verifyPresent = check is null ? "" : check.Present.ToString(CultureInfo.InvariantCulture);
        var verifyExpected = check is null ? "" : check.Expected.ToString(CultureInfo.InvariantCulture);
        var verifyMissing = check is null ? "" : check.Missing.ToString(CultureInfo.InvariantCulture);
        var verifySize = check is null ? "" : check.SizeMismatch.ToString(CultureInfo.InvariantCulture);
        var verifyErrors = check is null ? "" : check.Errors.ToString(CultureInfo.InvariantCulture);
        var uploadSuccess = upload is null ? "" : upload.Success ? "true" : "false";
        var uploadFiles = upload is null ? "" : upload.FilesUploaded.ToString(CultureInfo.InvariantCulture);
        var uploadBytes = upload is null ? "" : upload.BytesUploaded.ToString(CultureInfo.InvariantCulture);

        var row = string.Join(",",
            Csv(task.Name),
            Csv(task.Type.ToString()),
            Csv(result.StartedUtc.ToString("o", CultureInfo.InvariantCulture)),
            result.Duration.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture),
            result.Success ? "true" : "false",
            result.FilesCopied,
            result.FilesSkipped,
            result.Errors,
            result.BytesCopied,
            avg,
            Csv(result.OutputPath),
            Csv(result.Message),
            verifySuccess,
            verifyPresent,
            verifyExpected,
            verifyMissing,
            verifySize,
            verifyErrors,
            uploadSuccess,
            uploadFiles,
            uploadBytes,
            Csv(string.Join("; ", result.FailedFiles)));

        return header + Environment.NewLine + row + Environment.NewLine;
    }

    private static string Csv(string? value)
    {
        value ??= "";
        if (value.Contains('"') || value.Contains(',') || value.Contains('\n') || value.Contains('\r'))
            return '"' + value.Replace("\"", "\"\"") + '"';
        return value;
    }

    private static string Esc(string? value) =>
        System.Net.WebUtility.HtmlEncode(value ?? "");
}
