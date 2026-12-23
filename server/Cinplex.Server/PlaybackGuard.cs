namespace Cinplex.Server;

// Промежутки между HTTP Range бывают и при заполненном буфере, и на паузе.
// Открытый плеер удерживает сервер до выхода, независимо от количества чтений.
internal sealed class PlaybackGuard
{
    private readonly Dictionary<long, Guid> sessions = [];
    private int readers;
    private bool installing;

    internal bool Idle
    {
        get { lock (sessions) return !installing && readers == 0 && sessions.Count == 0; }
    }

    internal bool TryInstall()
    {
        lock (sessions)
        {
            if (!Idle)
                return false;
            installing = true;
            return true;
        }
    }

    internal IDisposable? TryRead()
    {
        lock (sessions)
        {
            if (installing)
                return null;
            readers++;
            return new Reading(this);
        }
    }

    private sealed class Reading(PlaybackGuard owner) : IDisposable
    {
        public void Dispose()
        {
            lock (owner.sessions)
                owner.readers--;
        }
    }

    internal void Start(long device, Guid session)
    {
        lock (sessions)
            sessions[device] = session;
    }

    internal void Finish(long device, Guid session)
    {
        lock (sessions)
            if (sessions.GetValueOrDefault(device) == session)
                sessions.Remove(device);
    }

    internal void Forget(long device)
    {
        lock (sessions)
            sessions.Remove(device);
    }
}
