namespace FlyleafLib.MediaFramework;

public abstract class RunThreadBase : NotifyPropertyChanged
{
    enum WorkerState { Exited, Active, Parked, Exiting }

    WorkerState workerState = WorkerState.Exited; // Protected by lockStatus.
    volatile Status _Status = Status.Stopped;
    public Status               Status          {
        get => _Status;
        set
        {
            lock (lockStatus)
            {
                bool terminal = value is Status.Stopping or Status.Stopped or Status.Ended;
                if (workerState == WorkerState.Exiting && !terminal)
                    return;

                Status previous = _Status;
                if (CanTrace && _Status != Status.QueueFull && value != Status.QueueFull && _Status != Status.QueueEmpty && value != Status.QueueEmpty)
                    Log.Trace($"{_Status} -> {value}");

                _Status = value;

                // Caller-side decode can reach EOF while the worker is parked.
                if (terminal && workerState != WorkerState.Exited)
                {
                    if (workerState == WorkerState.Parked)
                        threadARE.Set();
                    workerState = WorkerState.Exiting;
                }

                if (previous is Status.Pausing or Status.Draining)
                    Monitor.PulseAll(lockStatus);
            }
        }
    }
    public bool                 IsRunning       {
        get
        {
            lock (lockStatus)
                return workerState == WorkerState.Active;
        }
    }

    public bool                 Disposed        { get; protected set; } = true;
    public int                  UniqueId        { get; protected set; } = -1;
    public bool                 PauseOnQueueFull{ get; set; }

    protected volatile bool     CriticalArea;
    protected Thread            thread;
    protected AutoResetEvent    threadARE       = new(false);
    protected string            threadName      {
        get => _threadName;
        set
        {
            _threadName = value;
            Log = new(("[#" + UniqueId + "]").PadRight(8, ' ') + $" [{threadName}] ");
        }
    }
    string _threadName;

    internal LogHandler         Log;
    internal object             lockActions     = new();
    internal object             lockStatus      = new();

    public RunThreadBase(int uniqueId = -1)
        => UniqueId = uniqueId == -1 ? GetUniqueId() : uniqueId;

    public void Pause()
    {
        lock (lockActions)
        lock (lockStatus)
        {
            PauseOnQueueFull = false;

            if (Disposed || workerState != WorkerState.Active)
                return;

            if (Status != Status.Pausing)
                Status = Status.Pausing;

            if (thread != Thread.CurrentThread)
                while (workerState == WorkerState.Active && Status == Status.Pausing)
                    Monitor.Wait(lockStatus);
        }
    }
    public void Start()
    {
        lock (lockActions)
        lock (lockStatus)
        {
            int retries = 1;
            while (workerState == WorkerState.Active && CriticalArea)
            {
                Monitor.Wait(lockStatus, 5); // Recheck the packet-queue critical area.

                retries++;
                if (retries > 16)
                {
                    if (CanTrace) Log.Trace($"Start() exhausted");
                    return;
                }
            }

            if (Disposed)
                return;

            PauseOnQueueFull = false;

            // A flush can clear EOF before the previous worker finishes exiting.
            while (Status != Status.Ended &&
                   (workerState == WorkerState.Exiting ||
                    (workerState == WorkerState.Active && Status is (Status.Draining or Status.Pausing))))
            {
                if (thread == Thread.CurrentThread)
                    return;

                Monitor.Wait(lockStatus);
            }

            if (Status == Status.Ended || workerState == WorkerState.Active)
                return;

            if (workerState == WorkerState.Parked)
            {
                workerState = WorkerState.Active;
                Status = Status.Running;
                threadARE.Set();
                return;
            }

            thread = new(Run)
            {
                #if DEBUG
                Name = $"[#{UniqueId}] [{threadName}]",
                #endif
                IsBackground = true,
            };
            workerState = WorkerState.Active;
            Status = Status.Running;
            try
            {
                thread.Start();
            }
            catch
            {
                workerState = WorkerState.Exited;
                Status = Status.Stopped;
                throw;
            }
        }
    }
    public virtual void Stop()
    {
        lock (lockActions)
        lock (lockStatus)
        {
            PauseOnQueueFull = false;

            if (workerState is WorkerState.Active or WorkerState.Parked)
                Status = Status.Stopping;

            // Ended can be published before the worker has released its codec or format context.
            if (thread != Thread.CurrentThread)
                while (workerState != WorkerState.Exited)
                    Monitor.Wait(lockStatus);
        }
    }

    protected void Run()
    {
        Status exitStatus;
        try
        {
            if (CanDebug) Log.Debug($"Thread started ({Status})");

            while (true)
            {
                bool park;
                lock (lockStatus)
                {
                    if (workerState == WorkerState.Exiting || Status is not (Status.Running or Status.Pausing))
                    {
                        workerState = WorkerState.Exiting;
                        break;
                    }

                    park = Status == Status.Pausing;
                    if (park)
                    {
                        // Reset and publish Paused under the same lock used to resume or stop.
                        threadARE.Reset();
                        workerState = WorkerState.Parked;
                        Status = Status.Paused;
                    }
                }

                if (!park)
                {
                    RunInternal();
                    continue;
                }

                threadARE.WaitOne();
                lock (lockStatus)
                    if (workerState == WorkerState.Parked)
                    {
                        workerState = WorkerState.Active;
                        if (Status == Status.Paused)
                            Status = Status.Running;
                    }
            }
        }
        finally
        {
            lock (lockStatus)
            {
                if (Status != Status.Ended)
                    Status = Status.Stopped;

                exitStatus = Status;
                CriticalArea = false;
                workerState = WorkerState.Exited;
                Monitor.PulseAll(lockStatus);
            }
        }

        if (CanDebug) Log.Debug($"Thread stopped ({exitStatus})");
    }
    protected abstract void RunInternal();
}

public enum Status
{
    Opening,

    Stopping,
    Stopped,

    Pausing,
    Paused,

    Running,
    QueueFull,
    QueueEmpty,
    Draining,

    Ended
}
