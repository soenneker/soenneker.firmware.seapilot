using System;
using Soenneker.Locks.Files;
using System.IO;
using System.IO.Compression;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Soenneker.Compression.Zip.Abstract;
using ZipExtractionOptions = Soenneker.Compression.Zip.Options.ZipExtractionOptions;
using Soenneker.Firmware.SeaPilot.Dtos;
using Soenneker.Firmware.SeaPilot.Options;
using Soenneker.OpenSeaChest.Util.Dtos;
using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.File.Abstract;

namespace Soenneker.Firmware.SeaPilot;

/// <summary>Resolves the primary firmware image in a serial-specific Seagate ZIP offering.</summary>
public sealed class FirmwarePackageResolver(IZipUtil zipUtil, IFileUtil files, IDirectoryUtil directories,
    FirmwareFileStore store, IOptions<SeaPilotOptions> options)
{
    public async Task<FirmwareImageSelection> Prepare(FirmwareDownload package, CancellationToken token)
    {
        if (!Path.GetExtension(package.FilePath).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Automatic updates require a Seagate ZIP package; executable installers are not supported.");
        await directories.Create(options.Value.CacheDirectory, cancellationToken: token);
        await using FileLockLease lease = await new FileLock(Path.Combine(options.Value.CacheDirectory, "cache.lock")).Acquire(token);
        string entry;
        string revision;
        await using (FileStream input = files.OpenRead(package.FilePath))
        await using (var archive = new ZipArchive(input, ZipArchiveMode.Read))
        {
            entry = SelectPrimaryImage(archive.Entries, static e => e.FullName);
            revision = GetRevision(entry);
            if (!revision.Equals(GetRevision(package.FilePath), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Package and primary image revisions disagree.");
        }
        string temporary = await directories.CreateTempDirectory(cancellationToken: token);
        try
        {
            await zipUtil.Extract(package.FilePath, temporary, new ZipExtractionOptions
            {
                MaximumEntryCount = 10000,
                MaximumEntrySize = options.Value.MaximumDownloadBytes,
                MaximumTotalUncompressedSize = checked(options.Value.MaximumDownloadBytes * 4)
            }, token);
            string source = Path.Combine(temporary, entry.Replace('/', Path.DirectorySeparatorChar));
            await store.ValidateRawImage(source, token);
            FirmwareDownload image = await store.Save(source, Path.GetFileName(source),
                Path.Combine(options.Value.CacheDirectory, "images", package.Sha256), package.Firmware,
                options.Value.MaximumDownloadBytes, token);
            return new FirmwareImageSelection { FilePath = image.FilePath, TargetRevision = revision, Sha256 = image.Sha256 };
        }
        finally { await directories.Delete(temporary, cancellationToken: CancellationToken.None); }
    }

    public static string SelectPrimaryImage(string[] entries)
    {
        ArgumentNullException.ThrowIfNull(entries, "source");
        return SelectPrimaryImage(entries, static path => path);
    }

    private static string SelectPrimaryImage<T>(IReadOnlyList<T> entries, Func<T, string> getPath)
    {
        // Seagate's current image sits directly in firmware/. Nested previous/subrelease images are not upgrade candidates.
        string? image = null;
        int count = entries.Count;
        for (int i = 0; i < count; i++)
        {
            string path = getPath(entries[i]);
            if (!path.EndsWith(".lod", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
                continue;
            if (path.Contains('\\'))
                continue;

            int slash = path.IndexOf('/');
            if (slash >= 0 && (!path.AsSpan(0, slash).Equals("firmware", StringComparison.OrdinalIgnoreCase) ||
                               path.AsSpan(slash + 1).Contains('/')))
                continue;

            if (image is not null)
                throw new InvalidDataException(_invalidPackage);
            image = path;
        }

        return image ?? throw new InvalidDataException(_invalidPackage);
    }

    private const string _invalidPackage = "Package must contain exactly one primary raw image at its root or directly in firmware/. Nested previous/subrelease images are excluded.";

    public static string GetRevision(string filename)
    {
        string name = Path.GetFileNameWithoutExtension(filename);
        Match match = Regex.Match(name, @"-([A-Za-z]{1,4}[0-9]{2,8})$", RegexOptions.CultureInvariant);
        return match.Success ? match.Groups[1].Value.ToUpperInvariant() :
            throw new InvalidDataException("The package does not identify a supported firmware revision in its filename.");
    }

    public static bool NeedsUpdate(string installed, string target)
    {
        if (installed.Equals(target, StringComparison.OrdinalIgnoreCase)) return false;
        if (!TryParseRevision(installed, out ReadOnlySpan<char> oldBranch, out int oldNumber) ||
            !TryParseRevision(target, out ReadOnlySpan<char> newBranch, out int newNumber) ||
            !oldBranch.Equals(newBranch, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Cannot establish an automatic upgrade path between these firmware branches.");

        return newNumber > oldNumber;
    }

    internal static bool TryParseRevision(string revision, out ReadOnlySpan<char> branch, out int number)
    {
        ArgumentNullException.ThrowIfNull(revision);
        // Preserve the optional final LF accepted by the previous regex end anchor.
        ReadOnlySpan<char> value = revision.AsSpan();
        if (value.EndsWith('\n'))
            value = value[..^1];

        int letters = 0;
        while (letters < value.Length && letters < 4 && char.IsAsciiLetter(value[letters]))
            letters++;

        branch = value[..letters];
        number = 0;
        if (letters == 0 || value.Length - letters is < 2 or > 8)
            return false;

        foreach (char digit in value[letters..])
        {
            if (!char.IsAsciiDigit(digit))
                return false;
            number = number * 10 + (digit - '0');
        }
        return true;
    }

    public static void ValidateSectorSize(OpenSeaChestDrive drive, string image)
    {
        string name = Path.GetFileName(image).ToUpperInvariant();
        uint? required = name.Contains("-512E-") || name.Contains("-512N-") || name.Contains("-5XXE-") ? 512u :
            name.Contains("-4KN-") ? 4096u : null;
        if (required is not null && drive.LogicalBlockSizeBytes != required)
            throw new InvalidDataException("Drive logical sector size is unknown or does not match the firmware image.");
    }
}

