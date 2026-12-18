namespace Qx.Game;

internal sealed class SharedLoadOperation<TResult>(TimeProvider time_provider, long epoch)
{
    private long _last_activity = time_provider.GetTimestamp();

    public TaskCompletionSource<TResult> Completion { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    public long Epoch { get; } = epoch;
    public int Waiters { get; set; }
    public bool RequestSent { get; set; }
    public bool HasResponse { get; private set; }
    public bool HasFragments { get; private set; }
    public long LastActivityTimestamp => Volatile.Read(ref _last_activity);

    public bool IsExpired(TimeSpan lease) =>
        time_provider.GetElapsedTime(Volatile.Read(ref _last_activity)) >= lease;

    public void Touch(bool received_fragment = false)
    {
        HasResponse = true;
        if (received_fragment)
            HasFragments = true;
        Volatile.Write(ref _last_activity, time_provider.GetTimestamp());
    }
}
