using System;
using System.Collections.Generic;
using System.Linq;

namespace Durango.Online;

/// <summary>
/// Allocates unique four-digit kHz frequencies for player characters.
/// The assigned value is stored in AppearPlayer.Freq, which is part of the character save.
/// </summary>
public static class PlayerFrequencyAllocator
{
    public const int MinimumFrequency = 1;
    public const int MaximumFrequency = 9999;

    /// <summary>
    /// Repairs old character saves in deterministic slot order. Existing valid, unique
    /// frequencies are retained; zero, out-of-range, and duplicate values are reassigned.
    /// The returned contexts are the only ones that need to be saved again.
    /// </summary>
    public static IReadOnlyList<PlayerContext> Reconcile(IEnumerable<PlayerContext> players)
    {
        PlayerContext[] ordered = (players ?? Enumerable.Empty<PlayerContext>())
            .Where(player => player != null)
            .OrderBy(player => player.PlayerSlot)
            .ThenBy(player => player.EntityId, StringComparer.Ordinal)
            .ToArray();

        var used = new HashSet<int>();
        var reassigned = new List<PlayerContext>();
        foreach (PlayerContext player in ordered)
        {
            int frequency = player.AppearPlayer.Freq;
            if (IsValid(frequency) && used.Add(frequency))
                continue;

            reassigned.Add(player);
        }

        foreach (PlayerContext player in reassigned)
        {
            int frequency = NextAvailable(used);
            SetFrequency(player, frequency);
            used.Add(frequency);
        }

        return reassigned;
    }

    /// <summary>
    /// Ensures a newly-created character has an unused frequency among existing characters.
    /// A valid current assignment is kept when it is not already occupied.
    /// </summary>
    public static bool EnsureUnique(PlayerContext player, IEnumerable<PlayerContext> existingPlayers)
    {
        if (player == null) throw new ArgumentNullException(nameof(player));

        var used = new HashSet<int>();
        foreach (PlayerContext existing in existingPlayers ?? Enumerable.Empty<PlayerContext>())
        {
            if (existing == null || ReferenceEquals(existing, player))
                continue;
            if (!string.IsNullOrEmpty(player.EntityId) &&
                string.Equals(existing.EntityId, player.EntityId, StringComparison.Ordinal))
                continue;

            int frequency = existing.AppearPlayer.Freq;
            if (IsValid(frequency))
                used.Add(frequency);
        }

        int current = player.AppearPlayer.Freq;
        if (IsValid(current) && !used.Contains(current))
            return false;

        SetFrequency(player, NextAvailable(used));
        return true;
    }

    private static bool IsValid(int frequency) =>
        frequency >= MinimumFrequency && frequency <= MaximumFrequency;

    private static int NextAvailable(HashSet<int> used)
    {
        for (int frequency = MinimumFrequency; frequency <= MaximumFrequency; frequency++)
        {
            if (!used.Contains(frequency))
                return frequency;
        }

        throw new InvalidOperationException(
            $"No unique player frequency remains in the supported range {MinimumFrequency:D4}-{MaximumFrequency:D4} kHz.");
    }

    private static void SetFrequency(PlayerContext player, int frequency)
    {
        Messages.AppearPlayer appear = player.AppearPlayer;
        appear.Freq = frequency;
        player.AppearPlayer = appear;
    }
}
