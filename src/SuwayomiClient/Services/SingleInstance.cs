using System;
using System.IO;

namespace Suwayomi.Client.Services;

/// <summary>
/// 单实例守卫：独占数据目录下的 instance.lock 文件，后来的进程拿不到就直接退出。
///
/// 这里刻意不用具名 <c>Mutex</c>：在 Unix 上 .NET 把它实现成 shm 目录下的一个文件，
/// 而目录名带进程会话 id（…/T/.dotnet/shm/session&lt;pid&gt;/），从不同会话启动的两个进程
/// 会各自拿到一把「同名但不同文件」的锁，互相看不见——现象就是能同时开好几个窗口。
/// 文件锁（Unix 上的 flock、Windows 上的独占句柄）落在同一个真实路径上，与会话无关；
/// 而且锁归内核所有，进程退出（包括被 kill -9）时自动释放，不会留下需要清理的陈旧锁。
/// </summary>
public static class SingleInstance
{
    private static readonly object Gate = new();
    private static FileStream? _lock;

    /// <summary>锁文件放在数据目录里：只有用同一份数据的实例才需要互斥。</summary>
    private static string LockFile => Path.Combine(AppPaths.DataRoot, "instance.lock");

    /// <summary>拿到锁返回 true；已经有实例在跑返回 false。</summary>
    public static bool TryAcquire()
    {
        lock (Gate)
        {
            if (_lock is not null)
            {
                return true;
            }

            try
            {
                // FileShare.None：Unix 上对应 flock(LOCK_EX | LOCK_NB)，Windows 上是独占句柄。
                // 两边都会在已有持有者时直接抛 IOException，不必自己等。
                _lock = new FileStream(
                    LockFile,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.None);

                WriteOwnerPid(_lock);
                return true;
            }
            catch (IOException)
            {
                // 文件被别的进程独占着——正是我们要拦下的情况。
                _lock = null;
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                _lock = null;
                return false;
            }
            catch (Exception)
            {
                // 极少数环境（只读数据目录、文件系统不支持锁）没法判断：
                // 宁可放行，也不能让人打不开应用。
                _lock = null;
                return true;
            }
        }
    }

    /// <summary>第二个实例做的事：留一行提示后安静退出。</summary>
    public static void NotifyAlreadyRunning()
    {
        try
        {
            Console.Error.WriteLine("Suwayomi Aether 已经在运行，本次启动已取消。");
        }
        catch (Exception)
        {
            // 没有控制台（从访达/桌面启动）时忽略。
        }
    }

    public static void Release()
    {
        lock (Gate)
        {
            if (_lock is null)
            {
                return;
            }

            try
            {
                _lock.Dispose();
            }
            catch (Exception)
            {
                // 进程退出前释放失败也无所谓，内核会收尾。
            }
            finally
            {
                _lock = null;
            }
        }
    }

    /// <summary>把 pid 写进锁文件，方便排查「是谁占着」；写不进去不影响互斥本身。</summary>
    private static void WriteOwnerPid(FileStream stream)
    {
        try
        {
            stream.SetLength(0);
            var bytes = System.Text.Encoding.UTF8.GetBytes(
                Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush();
        }
        catch (Exception)
        {
            // 只读挂载等情况下静默：锁已经拿到了，这行 pid 只是锦上添花。
        }
    }
}
