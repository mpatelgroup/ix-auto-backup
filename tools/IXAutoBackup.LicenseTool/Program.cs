using System.Text;
using System.Text.Json;
using IXAutoBackup.Core.Licensing;

namespace IXAutoBackup.LicenseTool;

/// <summary>
/// Vendor-side license tool. The private key lives in license\private-key.pem
/// and must NEVER be distributed with the application.
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            PrintUsage();
            return 1;
        }

        try
        {
            return args[0].ToLowerInvariant() switch
            {
                "genkey" => GenKey(),
                "issue" => Issue(args.Skip(1).ToArray()),
                "list" => ListKeys(args.Skip(1).ToArray()),
                "verify" => Verify(args),
                _ => Unknown(args[0])
            };
        }
        catch (Exception ex)
        {
            Console.WriteLine("ERROR: " + ex.Message);
            return 1;
        }
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            IX Auto Backup license tool

            genkey                          Create license\private-key.pem and print the public key
            issue <name> <email> [days]     Issue a key (default 365 days), prints it and logs it to license\issued-keys.csv
            list [--full]                   Show all issued keys with status (--full prints full keys)
            verify <key>                    Validate a key and show its payload
            """);
    }

    private static int Unknown(string command)
    {
        Console.WriteLine($"Unknown command '{command}'.");
        PrintUsage();
        return 1;
    }

    private static string PrivateKeyPath =>
        Path.Combine(FindRepoRoot(), "license", "private-key.pem");

    private static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir, "license")))
            dir = Path.GetDirectoryName(dir);
        return dir ?? Directory.GetCurrentDirectory();
    }

    private static int GenKey()
    {
        var (privatePem, publicPem) = LicenseIssuer.CreateKeyPair();
        var path = PrivateKeyPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path))
        {
            Console.WriteLine($"Refusing to overwrite existing key: {path}");
            return 1;
        }
        File.WriteAllText(path, privatePem);
        Console.WriteLine($"Private key written to: {path}");
        Console.WriteLine();
        Console.WriteLine("Public key (embed this in LicenseGate.PublicKeyPem):");
        Console.WriteLine(publicPem);
        return 0;
    }

    private static int Issue(string[] rest)
    {
        if (rest.Length < 2)
        {
            Console.WriteLine("usage: issue <name> <email> [days]");
            return 1;
        }
        var days = rest.Length >= 3 && int.TryParse(rest[2], out var d) ? d : 365;
        var privatePem = File.ReadAllText(PrivateKeyPath);
        var key = LicenseIssuer.Issue(privatePem, rest[0], rest[1], days);

        // Decode the payload for the exact issue/expiry timestamps.
        var parts = key.Split('.');
        var data = JsonSerializer.Deserialize<LicenseData>(
            Encoding.UTF8.GetString(Convert.FromBase64String(parts[1])))!;

        LogIssue(data, key);

        Console.WriteLine($"Valid for {days} days (expires {data.ExpiresUtc:yyyy-MM-dd} UTC):");
        Console.WriteLine();
        Console.WriteLine(key);
        Console.WriteLine();
        Console.WriteLine($"Logged to {IssuedLogPath}");
        return 0;
    }

    private static int ListKeys(string[] rest)
    {
        var full = rest.Any(a => a.Equals("--full", StringComparison.OrdinalIgnoreCase));
        var path = IssuedLogPath;
        if (!File.Exists(path))
        {
            Console.WriteLine("No issued keys yet.");
            return 0;
        }

        var lines = File.ReadAllLines(path);
        var rows = lines.Skip(1).Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
        if (rows.Count == 0)
        {
            Console.WriteLine("No issued keys yet.");
            return 0;
        }

        Console.WriteLine($"{"Issued",-12} {"Expires",-12} {"Status",-8} {"Customer",-26} {"Email",-28} Key");
        Console.WriteLine(new string('-', full ? 40 : 130));
        foreach (var line in rows)
        {
            var f = ParseCsvLine(line);
            if (f.Length < 6)
                continue;
            var status = DateTime.TryParse(f[1], out var exp) && exp > DateTime.UtcNow
                ? "VALID"
                : "EXPIRED";
            var keyShown = full || f[5].Length <= 48
                ? f[5]
                : f[5][..48] + "…";
            Console.WriteLine(
                $"{Short(f[0], 10),-12} {Short(f[1], 10),-12} {status,-8} {Short(f[2], 26),-26} {Short(f[3], 28),-28} {keyShown}");
        }
        Console.WriteLine();
        Console.WriteLine($"{rows.Count} key(s). Use --full to print complete keys.");
        return 0;
    }

    private static string IssuedLogPath =>
        Path.Combine(Path.GetDirectoryName(PrivateKeyPath)!, "issued-keys.csv");

    private static void LogIssue(LicenseData data, string key)
    {
        var path = IssuedLogPath;
        if (!File.Exists(path))
            File.AppendAllText(path, "issuedUtc,expiresUtc,name,email,days,key" + Environment.NewLine);
        var line = string.Join(",", new[]
        {
            Csv(data.IssuedUtc.ToString("O")),
            Csv(data.ExpiresUtc.ToString("O")),
            Csv(data.Licensee),
            Csv(data.Email),
            ((int)(data.ExpiresUtc - data.IssuedUtc).TotalDays).ToString(),
            Csv(key)
        });
        File.AppendAllText(path, line + Environment.NewLine);
    }

    private static string Csv(string value) =>
        "\"" + value.Replace("\"", "\"\"") + "\"";

    private static string[] ParseCsvLine(string line)
    {
        var fields = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (inQuotes)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else if (c == '"')
                {
                    inQuotes = false;
                }
                else
                {
                    current.Append(c);
                }
            }
            else if (c == '"')
            {
                inQuotes = true;
            }
            else if (c == ',')
            {
                fields.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }
        fields.Add(current.ToString());
        return fields.ToArray();
    }

    private static string Short(string value, int max) =>
        value.Length <= max ? value : value[..(max - 1)] + "…";

    private static int Verify(string[] args)
    {
        if (args.Length < 2)
        {
            Console.WriteLine("usage: verify <key>");
            return 1;
        }
        using var rsa = System.Security.Cryptography.RSA.Create();
        rsa.ImportFromPem(File.ReadAllText(PrivateKeyPath));
        var validator = new LicenseValidator(PemUtil.ToPem(rsa.ExportSubjectPublicKeyInfo(), "PUBLIC KEY"));

        var key = string.Join(" ", args.Skip(1));
        if (validator.TryValidate(key, out var data, out var error))
        {
            Console.WriteLine("VALID");
            Console.WriteLine($"  Licensee : {data!.Licensee}");
            Console.WriteLine($"  Email    : {data.Email}");
            Console.WriteLine($"  Plan     : {data.Plan}");
            Console.WriteLine($"  Issued   : {data.IssuedUtc:yyyy-MM-dd} UTC");
            Console.WriteLine($"  Expires  : {data.ExpiresUtc:yyyy-MM-dd} UTC");
            return 0;
        }
        Console.WriteLine("INVALID: " + error);
        return 1;
    }
}
