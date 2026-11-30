using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Suwayomi.Client.Services.Ocr;

/// <summary>
/// 可调上限的并发闸门：容量能在运行期改（设置页里改并发数不必重启）。
/// 语义和 SemaphoreSlim 一样，只是 <see cref="Limit"/> 调小时不会踢掉已经在跑的任务，
/// 新任务会等到在跑的数量落到新上限以下。
/// </summary>
internal sealed class ConcurrencyGate
{
    private readonly object _sync = new();
    private readonly Queue<TaskCompletionSource<bool>> _waiters = new();
    private int _limit;
    private int _active;

    /// <summary>OCR 并发上限的硬边界：每个并发位都要独占一份 OCR 模型并吃满 CPU，再高只会互相拖慢。</summary>
    public const int MaxLimit = 4;

    public ConcurrencyGate(int limit) => _limit = Math.Clamp(limit, 1, MaxLimit);

    public int Limit
    {
        get
        {
            lock (_sync)
            {
                return _limit;
            }
        }

        set
        {
            lock (_sync)
            {
                _limit = Math.Clamp(value, 1, MaxLimit);
                Drain();
            }
        }
    }

    public int Active
    {
        get
        {
            lock (_sync)
            {
                return _active;
            }
        }
    }

    /// <summary>拿一个执行位；拿不到就在队列里等，取消时会把自己从队列里摘掉。</summary>
    public Task EnterAsync(CancellationToken ct)
    {
        lock (_sync)
        {
            if (_active < _limit)
            {
                _active++;
                return Task.CompletedTask;
            }

            var waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Enqueue(waiter);

            if (ct.CanBeCanceled)
            {
                var registration = ct.Register(static state =>
                {
                    var (gate, source, token) = ((ConcurrencyGate, TaskCompletionSource<bool>, CancellationToken))state!;
                    gate.Cancel(source, token);
                }, (this, waiter, ct));

                // 拿到执行位以后取消登记就没意义了，但丢了也没关系：Cancel 里会判断是否还在队列。
                _ = waiter.Task.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);
            }

            return waiter.Task;
        }
    }

    /// <summary>归还执行位。</summary>
    public void Exit()
    {
        lock (_sync)
        {
            if (_active > 0)
            {
                _active--;
            }

            Drain();
        }
    }

    private void Cancel(TaskCompletionSource<bool> waiter, CancellationToken ct)
    {
        lock (_sync)
        {
            if (_waiters.Count == 0)
            {
                return;
            }

            // 从队列里摘掉：不能用 Clear，其他等待者还要按顺序排队。
            var kept = new List<TaskCompletionSource<bool>>(_waiters.Count);
            while (_waiters.Count > 0)
            {
                var item = _waiters.Dequeue();
                if (!ReferenceEquals(item, waiter))
                {
                    kept.Add(item);
                }
            }

            foreach (var item in kept)
            {
                _waiters.Enqueue(item);
            }

            waiter.TrySetCanceled(ct);
        }
    }

    /// <summary>把空出来的执行位按排队顺序发给等待者（调用方持锁）。</summary>
    private void Drain()
    {
        while (_waiters.Count > 0 && _active < _limit)
        {
            _active++;
            _waiters.Dequeue().TrySetResult(true);
        }
    }
}