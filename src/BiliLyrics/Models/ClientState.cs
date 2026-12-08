namespace BiliLyrics.Models;

public enum ClientState
{
    NotRunning,
    RunningNormal,
    Connected,
    Busy,
}

public sealed record ClientSnapshot(
    ClientState State,
    int ProcessCount,
    int DebugPort,
    bool PathExists,
    string? BusyText = null);

public sealed record ActionResult(bool Success, string? Error = null)
{
    public static ActionResult Ok { get; } = new(true);

    public static ActionResult Fail(string error) => new(false, error);
}
