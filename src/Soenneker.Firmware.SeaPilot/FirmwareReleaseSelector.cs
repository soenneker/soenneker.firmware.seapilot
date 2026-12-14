using System;
using System.Collections.Generic;
using System.IO;
using Soenneker.Firmware.SeaPilot.Dtos;

namespace Soenneker.Firmware.SeaPilot;

/// <summary>Selects the newest unambiguous offering within a compatible firmware branch.</summary>
public static class FirmwareReleaseSelector
{
    public static (FirmwareRelease Release, string Revision) Select(
        IReadOnlyList<(FirmwareRelease Release, string Revision)> offerings, string? installedRevision)
    {
        ReadOnlySpan<char> branch = default;
        if (installedRevision is not null && !FirmwarePackageResolver.TryParseRevision(installedRevision, out branch, out _))
            throw new InvalidDataException("An offering has an unknown firmware revision; latest selection is ambiguous.");

        (FirmwareRelease Release, string Revision) latest = default;
        int latestNumber = -1;
        bool ambiguous = false;
        for (int i = 0; i < offerings.Count; i++)
        {
            var offering = offerings[i];
            if (!FirmwarePackageResolver.TryParseRevision(offering.Revision, out ReadOnlySpan<char> offeredBranch, out int number))
                throw new InvalidDataException("An offering has an unknown firmware revision; latest selection is ambiguous.");

            if (branch.IsEmpty)
                branch = offeredBranch;
            if (!branch.Equals(offeredBranch, StringComparison.OrdinalIgnoreCase))
            {
                if (installedRevision is null)
                    throw new InvalidDataException("Cannot select the latest firmware across different branches without an installed revision.");
                continue;
            }

            if (number > latestNumber)
            {
                latest = offering;
                latestNumber = number;
                ambiguous = false;
            }
            else if (number == latestNumber && offering.Release.DownloadUri != latest.Release!.DownloadUri)
                ambiguous = true;
        }

        if (latestNumber < 0)
            throw new InvalidDataException("No offering matches the installed firmware branch.");
        if (ambiguous)
            throw new InvalidDataException("Multiple distinct packages offer the latest firmware revision.");

        return latest;
    }
}
