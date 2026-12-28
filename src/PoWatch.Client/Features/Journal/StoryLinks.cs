using PoWatch.Client.Services;
using PoWatch.Shared.Models;

namespace PoWatch.Client.Features.Journal;

/// <summary>The Journal's addresses, so every link to a session or a day agrees.</summary>
public static class StoryLinks
{
    public static string Session(Guid sessionId) => $"journal/s/{sessionId}";

    public static string Day(DateOnly day) => $"journal/{DisplayText.DayKey(day)}";

    public static string DayOf(SessionDto session) => Day(DateOnly.FromDateTime(session.StartedUtc.ToLocalTime().DateTime));
}
