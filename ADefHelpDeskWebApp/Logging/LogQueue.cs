#nullable enable
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.Logging
{
    /// <summary>
    /// Log rows wait here in memory. Adding a row never fails and never waits,
    /// so a storage outage cannot stop someone opening a ticket.
    /// </summary>
    public static class LogQueue
    {
        public const int Capacity = 10000;
        private static long _dropped;

        private static Channel<LogEntry> _channel = Create();

        private static Channel<LogEntry> Create() =>
            Channel.CreateBounded<LogEntry>(
                new BoundedChannelOptions(Capacity) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = false },
                dropped => Interlocked.Increment(ref _dropped));

        public static void Enqueue(LogEntry entry)
        {
            _channel.Writer.TryWrite(entry);
        }

        internal static ChannelReader<LogEntry> Reader => _channel.Reader;

        /// <summary>Rows dropped since the last call, because the queue was full.</summary>
        internal static long TakeDroppedCount() => Interlocked.Exchange(ref _dropped, 0);

        public static int Count => _channel.Reader.Count;

        /// <summary>Tests only: empties the queue.</summary>
        internal static void Reset()
        {
            _channel = Create();
            Interlocked.Exchange(ref _dropped, 0);
        }
    }

    /// <summary>Writes queued rows every 2 seconds. Keeps retrying while storage is down.</summary>
    public sealed class LogQueueWorker : BackgroundService
    {
        private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(5);
        private const int MaxBatch = 500;

        private readonly ILogStore _store;
        private readonly ILogger<LogQueueWorker> _logger;
        private readonly List<LogEntry> _pending = new();

        public LogQueueWorker(ILogStore store, ILogger<LogQueueWorker> logger)
        {
            _store = store;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            TimeSpan wait = Interval;

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(wait, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                bool ok = await FlushOnceAsync(CancellationToken.None);

                // Storage down: wait longer each time, up to 5 minutes
                wait = ok ? Interval : TimeSpan.FromSeconds(Math.Min(MaxWait.TotalSeconds, Math.Max(4, wait.TotalSeconds * 2)));
            }

            // Shutdown: flush for up to 10 seconds
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                while (!timeout.IsCancellationRequested && (LogQueue.Count > 0 || _pending.Count > 0))
                {
                    if (!await FlushOnceAsync(timeout.Token))
                    {
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Out of time
            }
        }

        /// <summary>Writes what is waiting. False when storage could not be reached.</summary>
        internal async Task<bool> FlushOnceAsync(CancellationToken ct)
        {
            long dropped = LogQueue.TakeDroppedCount();
            if (dropped > 0)
            {
                _logger.LogWarning("The log queue was full. {Dropped} of the oldest log rows were dropped.", dropped);
            }

            while (true)
            {
                while (_pending.Count < MaxBatch && LogQueue.Reader.TryRead(out var entry))
                {
                    _pending.Add(entry);
                }

                if (_pending.Count == 0)
                {
                    return true;
                }

                try
                {
                    await _store.WriteAsync(_pending, ct);
                    _pending.Clear();
                }
                catch (LogStorageNotConfiguredException)
                {
                    // Keep the rows until the wizard sets the connection
                    Requeue();
                    return false;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Log storage could not be reached. {Count} log rows are waiting.", _pending.Count + LogQueue.Count);
                    Requeue();
                    return false;
                }
            }
        }

        // Rows go back to the queue, where the capacity rule (drop the oldest) applies.
        // Each entry keeps its id, so rows that were already written are overwritten,
        // not duplicated, when the batch is written again.
        private void Requeue()
        {
            foreach (var entry in _pending)
            {
                LogQueue.Enqueue(entry);
            }

            _pending.Clear();
        }
    }
}
