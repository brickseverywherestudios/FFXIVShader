using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace FFXIVShader.Render;

/// <summary>
/// NVIDIA Ray Reconstruction needs four of NVIDIA's files that this plugin may not hand out (docs/renderer-plan.md, "Ray
/// Reconstruction"; the DLSS licence forbids shipping it inside an open-source project). So each user gets them straight from
/// NVIDIA: the plugin downloads NVIDIA's official Streamline SDK release from NVIDIA's GitHub, checks it is exactly the
/// expected file, shows NVIDIA's licences from inside it, and only after the user accepts unpacks the four files (each
/// checked again) and deletes the rest. Nothing about the user is sent anywhere.
/// </summary>
public static class NvidiaFiles
{
    public const string Version = "2.14.16";
    public const string PackageUrl = "https://github.com/NVIDIA-RTX/Streamline/releases/download/v2.14.16/streamline-sdk-v2.14.16.zip";
    public const string ReleasePage = "https://github.com/NVIDIA-RTX/Streamline/releases/tag/v2.14.16";
    public const long PackageBytes = 276_016_170;
    private const string PackageSha256 = "32041e51db0cab709a271b72a352281b690c2abbd669a827809401a5dd23956b";

    /// <summary>The files we need: where they are in NVIDIA's package, and their SHA-256.</summary>
    private static readonly (string Name, string InPackage, string Sha256)[] Wanted =
    {
        ("sl.interposer.dll", "bin/x64/sl.interposer.dll", "b1d7395aebd7b9722841d64dcf7433680020b6a8e421f851c16d5ba0c2182edf"),
        ("sl.common.dll", "bin/x64/sl.common.dll", "38eea3b4209afc455636ea372b5933d65fcc13becec6c84d101dcfc4d8648f75"),
        ("sl.dlss_d.dll", "bin/x64/sl.dlss_d.dll", "8dff36fd063094eb1f659e8d4dcd52c7423859a9c4a3df3796084c48412d60ac"),
        ("nvngx_dlssd.dll", "bin/x64/nvngx_dlssd.dll", "b49435ae346f227feafe7bbe937d88277ea0ee7323975ec06488f377fdb46cee"),
    };
    /// <summary>NVIDIA's licence texts in the package, kept next to the files.</summary>
    private static readonly (string Title, string InPackage, string SaveAs)[] Licences =
    {
        ("NVIDIA DLSS / RTX SDKs licence (nvngx_dlssd.dll)", "bin/x64/nvngx_dlss.license.txt", "nvngx_dlss.license.txt"),
        ("NVIDIA Streamline licence (sl.*.dll)", "license.txt", "streamline.license.txt"),
    };

    public enum State { Checking, Missing, Downloading, AwaitingConsent, Installing, Ready, Failed }

    public static volatile State Now = State.Checking;
    public static string Message { get; private set; } = "";
    /// <summary>While downloading: bytes so far.</summary>
    public static long Downloaded;
    /// <summary>While awaiting consent: NVIDIA's licence texts from the downloaded package.</summary>
    public static IReadOnlyList<(string Title, string Text)> LicenceTexts { get; private set; } = Array.Empty<(string, string)>();
    public static bool Ready => Now == State.Ready;

    private static string folder = "";
    private static CancellationTokenSource? cancel;
    private static string PartFile => Path.Combine(folder, "streamline-sdk.zip.part");
    private static string ZipFile => Path.Combine(folder, "streamline-sdk.zip");

    /// <summary>Plugin start: where the files live; checks them in the background.</summary>
    public static void Init(string nvidiaFolder)
    {
        folder = nvidiaFolder;
        Now = State.Checking;
        Task.Run(() =>
        {
            try
            {
                if (AllPresent()) { Now = State.Ready; Message = ""; return; }
                // A package downloaded earlier but not yet accepted: ask again.
                if (File.Exists(ZipFile) && Sha256Of(ZipFile) == PackageSha256) { ReadLicences(); Now = State.AwaitingConsent; return; }
                Now = State.Missing;
                Message = "";
            }
            catch (Exception e) { Fail("Could not check NVIDIA's files: " + e.Message); }
        });
    }

    private static bool AllPresent() =>
        Wanted.All(w => File.Exists(Path.Combine(folder, w.Name)) && Sha256Of(Path.Combine(folder, w.Name)) == w.Sha256);

    /// <summary>Download NVIDIA's package (button in the window).</summary>
    public static void StartDownload()
    {
        if (Now is not (State.Missing or State.Failed)) return;
        Now = State.Downloading;
        Downloaded = 0;
        Message = "";
        cancel = new CancellationTokenSource();
        var token = cancel.Token;
        Task.Run(async () =>
        {
            try
            {
                Directory.CreateDirectory(folder);
                using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("FFXIVShader-plugin");
                using var response = await http.GetAsync(PackageUrl, HttpCompletionOption.ResponseHeadersRead, token);
                response.EnsureSuccessStatusCode();
                using (var from = await response.Content.ReadAsStreamAsync(token))
                using (var to = new FileStream(PartFile, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
                using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                {
                    var buffer = new byte[1 << 20];
                    int n;
                    while ((n = await from.ReadAsync(buffer, token)) > 0)
                    {
                        await to.WriteAsync(buffer.AsMemory(0, n), token);
                        hash.AppendData(buffer, 0, n);
                        Interlocked.Add(ref Downloaded, n);
                    }
                    if (Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant() != PackageSha256)
                        throw new InvalidDataException("the download is not NVIDIA's expected package (checksum differs); nothing was installed");
                }
                File.Move(PartFile, ZipFile, true);
                ReadLicences();
                Now = State.AwaitingConsent;
            }
            catch (OperationCanceledException) { TryDelete(PartFile); Now = State.Missing; Message = "Download stopped."; }
            catch (Exception e) { TryDelete(PartFile); Fail("Download failed: " + e.Message); }
        });
    }

    public static void CancelDownload() => cancel?.Cancel();

    /// <summary>The user accepted NVIDIA's licences: unpack the four files, check each, delete the package.</summary>
    public static void Accept()
    {
        if (Now != State.AwaitingConsent) return;
        Now = State.Installing;
        Task.Run(() =>
        {
            try
            {
                InstallFrom(ZipFile, folder);
                TryDelete(ZipFile);
                Now = State.Ready;
                Message = "Installed. Our renderer starts by itself.";
                Plugin.Log.Information($"NVIDIA Streamline {Version} files installed after the user accepted NVIDIA's licences.");
            }
            catch (Exception e) { Fail("Installing failed: " + e.Message); }
        });
    }

    /// <summary>The user declined: the package goes, nothing is installed.</summary>
    public static void Decline()
    {
        if (Now != State.AwaitingConsent) return;
        TryDelete(ZipFile);
        LicenceTexts = Array.Empty<(string, string)>();
        Now = State.Missing;
        Message = "Declined: nothing installed, the download was deleted. Without these files our renderer stays off.";
    }

    /// <summary>Unpacks the wanted files from a checked package into a folder, each checked; also NVIDIA's licence texts.</summary>
    public static void InstallFrom(string zip, string into)
    {
        Directory.CreateDirectory(into);
        using var archive = OpenZip(zip);
        foreach (var (name, inPackage, sha) in Wanted)
        {
            var entry = archive.GetEntry(inPackage) ?? throw new InvalidDataException($"{inPackage} is not in the package");
            var temp = Path.Combine(into, name + ".new");
            entry.ExtractToFile(temp, true);
            if (Sha256Of(temp) != sha) { TryDelete(temp); throw new InvalidDataException($"{name} differs from the expected file"); }
            File.Move(temp, Path.Combine(into, name), true);
        }
        foreach (var (_, inPackage, saveAs) in Licences)
            archive.GetEntry(inPackage)?.ExtractToFile(Path.Combine(into, saveAs), true);
    }

    private static ZipArchive OpenZip(string path) => System.IO.Compression.ZipFile.OpenRead(path);

    private static void ReadLicences()
    {
        using var archive = OpenZip(ZipFile);
        var texts = new List<(string, string)>();
        foreach (var (title, inPackage, _) in Licences)
        {
            var entry = archive.GetEntry(inPackage);
            if (entry == null) continue;
            using var reader = new StreamReader(entry.Open());
            texts.Add((title, reader.ReadToEnd()));
        }
        LicenceTexts = texts;
    }

    public static string Sha256Of(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static void Fail(string why)
    {
        Message = why;
        Now = State.Failed;
        Plugin.Log.Warning("NVIDIA files: " + why);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
