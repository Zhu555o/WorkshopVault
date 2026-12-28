using System.Reflection;
using System.Text;
using QRCoder;

namespace WorkshopVault.App.Services;

/// <summary>QR rendering shared by the CLI (ASCII blocks) and GUI (PNG bytes) via QRCoder.</summary>
public static class QrRenderer
{
    public static string RenderAscii(string payload, bool invert = true)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.L);
        using var ascii = new AsciiQRCode(data);
        return ascii.GetGraphicSmall(drawQuietZones: true, invert: invert, endOfLine: Environment.NewLine);
    }

    public static byte[] RenderPng(string payload, int pixelsPerModule = 8)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.M);
        using var png = new PngByteQRCode(data);
        return png.GetGraphic(Math.Clamp(pixelsPerModule, 1, 40));
    }
}

/// <summary>Bundled license and notice texts (embedded from <c>LICENSE</c> and <c>notices/*.txt</c>).</summary>
public static class LicenseText
{
    private const string Prefix = "WorkshopVault.Notices.";

    private static readonly string[] PreferredOrder =
    [
        "LICENSE.txt", "sources.txt", "rimarcho-mit.txt", "steamkit.txt", "lgpl-2.1.txt", "qrcoder.txt",
        "zstdsharp.txt", "apache-2.0.txt", "dotnet.txt"
    ];

    public static IReadOnlyList<string> Names
    {
        get
        {
            var all = typeof(LicenseText).Assembly.GetManifestResourceNames()
                .Where(n => n.StartsWith(Prefix, StringComparison.Ordinal))
                .Select(n => n[Prefix.Length..])
                .ToList();
            return all
                .OrderBy(n => Array.IndexOf(PreferredOrder, n) is var i && i >= 0 ? i : int.MaxValue)
                .ThenBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
    }

    public static string? Read(string name)
    {
        using var stream = typeof(LicenseText).Assembly.GetManifestResourceStream(Prefix + name);
        if (stream == null) return null;
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    public static string Summary =>
        """
        WorkshopVault — MIT + No Capture License (MITNC-1.1; LicenseRef-MITNC-1.1)
        Copyright (c) 2026 Zhu555o. Source-available (not OSI Open Source); excludes Excluded Parties (see LICENSE.txt).

        Upstream & third-party components:
          * RimArcho connector/ (portions) — MIT License, Copyright (c) 2026 Touman Lin (notices/rimarcho-mit.txt)
          * SteamKit2 3.5.0 — GNU LGPL 2.1 (unmodified, dynamically linked; see 'Relinking' in README.md)
          * protobuf-net / protobuf-net.Core 3.4.30 — Apache License 2.0
          * ZstdSharp.Port 0.8.8 — MIT
          * QRCoder 1.9.0 — MIT
          * .NET runtime, WPF and Windows Desktop runtime — MIT

        LGPL 2.1: you may replace SteamKit2 with your own build. Source links and instructions are in
        notices/sources.txt and README.md ("LGPL 2.1 relinking").
        """;

    public static string Full()
    {
        var sb = new StringBuilder();
        sb.AppendLine(Summary.TrimEnd());
        foreach (var name in Names)
        {
            var text = Read(name);
            if (text == null) continue;
            sb.AppendLine();
            sb.AppendLine(new string('=', 78));
            sb.AppendLine(name);
            sb.AppendLine(new string('=', 78));
            sb.AppendLine(text.TrimEnd());
        }
        return sb.ToString();
    }

    public static string Version =>
        typeof(LicenseText).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
        ?? typeof(LicenseText).Assembly.GetName().Version?.ToString()
        ?? "0.0.0";
}
