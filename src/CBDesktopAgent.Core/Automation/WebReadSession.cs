using CBDesktopAgent.Core.Models;

namespace CBDesktopAgent.Core.Automation;

internal sealed record PublicWebPage(Uri Source, string Title, string Text,
    IReadOnlyList<(string Title, string Url)> Links)
{
    internal string Format(int offset) => ComputerUseEngine.FormatFetchedWebPage(Source, Title, Text, offset, Links);
}

/// <summary>Short-lived public page snapshots for a single task.</summary>
public sealed class WebReadSession
{
    private const int MaxPages = 12;
    private const int MaxCharacters = 1_000_000;
    private static readonly TimeSpan FreshFor = TimeSpan.FromSeconds(45);
    private readonly Dictionary<string, Observation> _entries = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private int _characters;

    private sealed record Observation(PublicWebPage Page, HashSet<int> ReadOffsets, long Recorded);

    internal static string GetUrl(DesktopAction action) =>
        (action.Url ?? action.AppOrPath ?? action.Text ?? string.Empty).Trim();

    internal bool TryRead(string url, int offset, out PublicWebPage? page, out bool repeated)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(url, out var observation) &&
                TimeProvider.System.GetElapsedTime(observation.Recorded) <= FreshFor)
            {
                page = observation.Page;
                repeated = !observation.ReadOffsets.Add(offset);
                return true;
            }
        }

        page = null;
        repeated = false;
        return false;
    }

    internal void Remember(string url, int offset, PublicWebPage page)
    {
        lock (_gate)
        {
            Remove(url);
            if (page.Text.Length > MaxCharacters) return;

            _entries[url] = new Observation(page, [offset], TimeProvider.System.GetTimestamp());
            _characters += page.Text.Length;
            while (_entries.Count > MaxPages || _characters > MaxCharacters)
                Remove(_entries.MinBy(pair => pair.Value.Recorded).Key);
        }
    }

    internal void Invalidate(string url)
    {
        lock (_gate) Remove(url);
    }

    private void Remove(string url)
    {
        if (_entries.Remove(url, out var entry))
            _characters -= entry.Page.Text.Length;
    }

    internal void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            _characters = 0;
        }
    }
}
