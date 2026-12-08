using System.Globalization;
using FamilyMoney.Updates;

namespace FamilyMoney.ReleaseTool;

internal static class Program
{
    public static int Main(string[] args)
    {
        try
        {
            if (args.Length == 0 || args[0] is "-h" or "--help")
            {
                PrintUsage();
                return args.Length == 0 ? 1 : 0;
            }

            var command = args[0];
            var options = ParseOptions(args.Skip(1).ToArray());
            return command switch
            {
                "generate" => Generate(options),
                "verify" => Verify(options),
                "keygen" => Keygen(options),
                "sign" => Sign(options),
                "verify-signature" => VerifySignature(options),
                _ => Unknown(command),
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"manifest: {ex.Message}");
            return 1;
        }
    }

    private static int Generate(IReadOnlyDictionary<string, string> options)
    {
        var manifest = ReleaseManifestBuilder.Build(
            Required(options, "version"),
            Required(options, "tag"),
            Integer(options, "version-code"),
            Optional(options, "channel") ?? "stable",
            Integer(options, "min-sdk", 23),
            Required(options, "windows"),
            Required(options, "android"),
            Optional(options, "linux"));

        var output = Required(options, "output");
        ReleaseManifestBuilder.Write(output, manifest);
        Console.WriteLine($"update.json: {output}");
        foreach (var (name, asset) in manifest.Platforms)
        {
            Console.WriteLine($"  {name}: {asset.Asset} ({asset.Size} bytes) {asset.Sha256}");
        }

        return 0;
    }

    private static int Verify(IReadOnlyDictionary<string, string> options)
    {
        var error = ReleaseManifestBuilder.Verify(
            Required(options, "manifest"),
            Required(options, "version"),
            Required(options, "tag"),
            Integer(options, "version-code"),
            Optional(options, "channel") ?? "stable",
            Integer(options, "min-sdk", 23),
            Required(options, "windows"),
            Required(options, "android"),
            Optional(options, "linux"));

        if (error != null)
        {
            Console.Error.WriteLine($"manifest: {error}");
            return 1;
        }

        Console.WriteLine("update.json проверен.");
        return 0;
    }

    private static int Unknown(string command)
    {
        Console.Error.WriteLine($"manifest: неизвестная команда {command}");
        PrintUsage();
        return 1;
    }

    private static int Keygen(IReadOnlyDictionary<string, string> options)
    {
        var (publicKey, privateKey) = ManifestSigner.GenerateKeyPair();
        var privatePath = Required(options, "private-key");
        var publicPath = Required(options, "public-key");
        WriteSecret(privatePath, privateKey);
        File.WriteAllText(publicPath, publicKey + Environment.NewLine);
        Console.WriteLine($"private key: {privatePath} (не коммитить, положить в GitHub secret)");
        Console.WriteLine($"public key:  {publicPath}");
        Console.WriteLine(publicKey);
        return 0;
    }

    private static int Sign(IReadOnlyDictionary<string, string> options)
    {
        var manifestPath = Required(options, "manifest");
        var privateKey = Required(options, "key");
        var output = Required(options, "output");
        var data = File.ReadAllBytes(manifestPath);
        var signature = ManifestSigner.Sign(data, privateKey);
        File.WriteAllText(output, signature + Environment.NewLine);
        Console.WriteLine($"signature: {output}");
        return 0;
    }

    private static int VerifySignature(IReadOnlyDictionary<string, string> options)
    {
        var manifestPath = Required(options, "manifest");
        var signaturePath = Required(options, "signature");
        var publicKey = Required(options, "public-key");
        var data = File.ReadAllBytes(manifestPath);
        var signature = File.ReadAllText(signaturePath).Trim();
        if (!ManifestSigner.Verify(data, signature, publicKey))
        {
            Console.Error.WriteLine("manifest: подпись неверна.");
            return 1;
        }

        Console.WriteLine("подпись update.json проверена.");
        return 0;
    }

    private static void WriteSecret(string path, string value)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(path, value + Environment.NewLine);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private static string Required(
        IReadOnlyDictionary<string, string> options,
        string name)
    {
        return options.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new ArgumentException($"не задан --{name}");
    }

    private static string? Optional(
        IReadOnlyDictionary<string, string> options,
        string name)
    {
        return options.TryGetValue(name, out var value) ? value : null;
    }

    private static int Integer(
        IReadOnlyDictionary<string, string> options,
        string name,
        int? fallback = null)
    {
        if (!options.TryGetValue(name, out var value))
        {
            return fallback ?? throw new ArgumentException($"не задан --{name}");
        }

        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var result)
            ? result
            : throw new ArgumentException($"--{name} должен быть числом");
    }

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            var argument = args[i];
            if (!argument.StartsWith("--", StringComparison.Ordinal))
            {
                throw new ArgumentException($"неожиданный аргумент {argument}");
            }

            var name = argument[2..];
            if (i + 1 >= args.Length)
            {
                throw new ArgumentException($"у --{name} нет значения");
            }

            result[name] = args[++i];
        }

        return result;
    }

    private static void PrintUsage()
    {
        Console.WriteLine(
            """
            FamilyMoney.ReleaseTool — генерация и проверка update.json.

              dotnet run --project tools/FamilyMoney.ReleaseTool -- generate \
                --version 0.261206.42 --tag v0.261206.42 --version-code 218749979 \
                --windows dist/FamilyMoney.Desktop-win-x64.zip \
                --android dist/FamilyMoney.Android.apk \
                --linux dist/FamilyMoney.Desktop-linux-x64.tar.gz \
                --output dist/update.json

              dotnet run --project tools/FamilyMoney.ReleaseTool -- verify \
                --manifest dist/update.json ... те же аргументы ...

              dotnet run --project tools/FamilyMoney.ReleaseTool -- keygen \
                --private-key manifest-private.key --public-key manifest-public.key

              dotnet run --project tools/FamilyMoney.ReleaseTool -- sign \
                --manifest dist/update.json --key <private-key-base64> --output dist/update.json.sig

              dotnet run --project tools/FamilyMoney.ReleaseTool -- verify-signature \
                --manifest dist/update.json --signature dist/update.json.sig --public-key <public-key-base64>
            """);
    }
}
