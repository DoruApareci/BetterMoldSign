using System.Security.Cryptography;
using System.Threading.Channels;

namespace BetterMoldSign.Server;

public sealed class SigningSessions : BackgroundService
{
    private readonly Channel<Session> queue = Channel.CreateBounded<Session>(new BoundedChannelOptions(8) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly Dictionary<string, Session> sessions = new(StringComparer.Ordinal);
    private readonly TimeProvider time;
    private readonly object sync = new();
    private bool shuttingDown;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    public SigningSessions(TimeProvider time) => this.time = time;

    public string Submit(string owner, string type, Func<byte[]> work)
    {
        lock (sync)
        {
            if (shuttingDown) throw new SessionStoppingException();
            foreach (string key in sessions.Where(s => s.Value.Done.Task.IsCompleted && time.GetUtcNow() - s.Value.Created > Lifetime).Select(s => s.Key).ToArray()) sessions.Remove(key);
            if (sessions.Count >= 8) throw new SessionCapacityException();
            string id = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            var session = new Session(id, owner, type, time.GetUtcNow(), work);
            sessions.Add(id, session);
            if (!queue.Writer.TryWrite(session)) { sessions.Remove(id); throw new SessionCapacityException(); }
            return id;
        }
    }

    public bool TryBeginShutdown()
    {
        lock (sync)
        {
            if (sessions.Values.Any(session => !session.Done.Task.IsCompleted)) return false;
            shuttingDown = true;
            queue.Writer.TryComplete();
            return true;
        }
    }

    public async Task<byte[]?> Get(string owner, string type, string id, CancellationToken cancellationToken)
    {
        Session? session;
        lock (sync)
        {
            sessions.TryGetValue(id, out session);
            if (session is null || session.Owner != owner || session.Type != type) return null;
            if (session.Done.Task.IsCompleted && time.GetUtcNow() - session.Created > Lifetime) { sessions.Remove(id); return null; }
        }
        try { return await session.Done.Task.WaitAsync(cancellationToken); }
        finally
        {
            if (session.Done.Task.IsCompleted) lock (sync) sessions.Remove(id);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var session in queue.Reader.ReadAllAsync(stoppingToken))
            {
                if (time.GetUtcNow() - session.Created > Lifetime)
                {
                    session.Done.TrySetException(new OperationCanceledException("Signing request expired."));
                    session.Work = null;
                    continue;
                }
                try { session.Done.TrySetResult(session.Work!()); }
                catch (Exception error) { session.Done.TrySetException(error); }
                finally { session.Work = null; }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            queue.Writer.TryComplete();
            lock (sync)
                foreach (var session in sessions.Values) { session.Done.TrySetCanceled(stoppingToken); session.Work = null; }
        }
    }

    private sealed class Session(string id, string owner, string type, DateTimeOffset created, Func<byte[]> work)
    {
        public string Id { get; } = id;
        public string Owner { get; } = owner;
        public string Type { get; } = type;
        public DateTimeOffset Created { get; } = created;
        public Func<byte[]>? Work { get; set; } = work;
        public TaskCompletionSource<byte[]> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

public sealed class SessionCapacityException : Exception;
public sealed class SessionStoppingException : Exception;
