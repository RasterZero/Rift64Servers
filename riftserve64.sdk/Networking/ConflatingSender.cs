using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace RiftServe64.Sdk.Networking;

/// <summary>
/// A single-drain send scheduler that decouples a fast producer (game logic)
/// from a slow, paced sink (the C64 link).
///
/// Submitted send actions run one at a time, in order, on one background task.
/// When the sink can't keep up and the queue backs up, actions tagged with the
/// same <paramref name="conflationKey"/> collapse to the most recently
/// submitted one ("last value wins"): a stale sprite position or HUD number is
/// simply replaced in place, so superseding state never piles up as a backlog
/// of obsolete frames. Actions submitted with a <c>null</c> key are
/// <b>sequential</b> — every one is delivered, in order, never dropped.
///
/// This is the producer/consumer half of the link's flow control: pair it with
/// a paced connection (e.g. <see cref="ThrottledClientConnection"/>) so the
/// drain runs at the wire rate, and the game loop never blocks on the socket.
///
/// Classify each stream once, per app:
///   - coalescable (key per identity): sprite positions, HUD/telemetry fields,
///     an alert/F-key bar, a dynamic screen region's redraw, cursor position.
///   - sequential (null key): text/comms, one-shot notices, SFX triggers,
///     scroll, save/restore, and any checked (ACK'd) upload.
/// </summary>
public sealed class ConflatingSender : IAsyncDisposable
{
    private sealed class Entry
    {
        public object? Key;
        public Func<CancellationToken, ValueTask> Send;
        public Entry(object? key, Func<CancellationToken, ValueTask> send) { Key = key; Send = send; }
    }

    private readonly object _gate = new();
    private readonly LinkedList<Entry> _queue = new();
    private readonly Dictionary<object, LinkedListNode<Entry>> _keyed = new();
    private readonly SemaphoreSlim _items = new(0);     // available queued actions
    private readonly SemaphoreSlim _slots;              // free capacity (back-pressure)
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _drain;
    private volatile Exception? _fault;

    /// <param name="capacity">
    /// Max distinct queued actions before a NEW submission back-pressures
    /// (awaits). Conflating an already-queued key never counts against this, so
    /// a flood of position updates for a fixed set of sprites stays bounded by
    /// the number of sprites, not the update rate.
    /// </param>
    public ConflatingSender(int capacity = 256)
    {
        if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity));
        _slots = new SemaphoreSlim(capacity, capacity);
        _drain = Task.Run(DrainLoopAsync);
    }

    /// <summary>Actions currently queued (for diagnostics / dashboards).</summary>
    public int PendingCount { get { lock (_gate) return _queue.Count; } }

    /// <summary>Completes when the sender stops; faults if a send action threw.</summary>
    public Task Completion => _completion.Task;

    /// <summary>
    /// Queue a send action. With a non-null <paramref name="conflationKey"/>, if
    /// an action for that key is still waiting it is replaced in place with this
    /// one (last value wins) and this call returns immediately. Otherwise the
    /// action is appended; if the queue is at capacity this awaits a free slot.
    /// </summary>
    public async ValueTask SubmitAsync(
        Func<CancellationToken, ValueTask> send,
        object? conflationKey = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(send);
        if (_fault is { } f) throw new InvalidOperationException("ConflatingSender has faulted.", f);

        // Fast path: replace an already-queued action for the same key.
        lock (_gate)
        {
            if (conflationKey != null && _keyed.TryGetValue(conflationKey, out var existing))
            {
                existing.Value.Send = send;
                return;
            }
        }

        // New action: take a capacity slot (this is the back-pressure point).
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
        await _slots.WaitAsync(linked.Token).ConfigureAwait(false);

        var added = false;
        lock (_gate)
        {
            if (conflationKey != null && _keyed.TryGetValue(conflationKey, out var existing))
            {
                existing.Value.Send = send;        // raced into existence — conflate instead
            }
            else
            {
                var node = _queue.AddLast(new Entry(conflationKey, send));
                if (conflationKey != null) _keyed[conflationKey] = node;
                added = true;
            }
        }

        if (added) _items.Release();
        else _slots.Release();                      // we conflated after all; give the slot back
    }

    private async Task DrainLoopAsync()
    {
        try
        {
            while (true)
            {
                await _items.WaitAsync(_cts.Token).ConfigureAwait(false);

                Entry entry;
                lock (_gate)
                {
                    var node = _queue.First!;       // one node per _items signal, so always present
                    _queue.RemoveFirst();
                    if (node.Value.Key != null) _keyed.Remove(node.Value.Key);
                    entry = node.Value;
                }
                _slots.Release();                   // freed a slot before the (slow) send

                await entry.Send(_cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            _completion.TrySetResult();
        }
        catch (Exception ex)
        {
            _fault = ex;
            _cts.Cancel();                          // release producers blocked on a slot
            _completion.TrySetException(ex);
        }
    }

    /// <summary>
    /// Waits until everything currently queued has been sent (or the sender
    /// faults). Submissions made after this call may not be included.
    /// </summary>
    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            if (_fault is { } f) throw new InvalidOperationException("ConflatingSender has faulted.", f);
            if (PendingCount == 0) return;
            await Task.Delay(5, cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { await _drain.ConfigureAwait(false); } catch { /* surfaced via Completion */ }
        _completion.TrySetResult();
        _cts.Dispose();
        _items.Dispose();
        _slots.Dispose();
    }
}
