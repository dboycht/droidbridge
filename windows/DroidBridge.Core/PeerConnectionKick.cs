using System.Net;
using System.Net.Sockets;

namespace DroidBridge.Core;

/// <summary>
/// 未建立 TCP 连接即被取消的请求兜底清理（不改变互斥、不替换 owner）：
/// Android 的 listener.accept() 在首连到达前阻塞，收不到 socket EOF，只能等 8 s 页面超时。
/// 取消方在移除 forward 前主动短连一次再优雅关闭并留出 EOF 传播时间，让对端既有 EOF/IOException 分支立即释放资源。
/// 全程 best-effort，绝不抛异常、绝不阻塞超过小预算。
/// </summary>
internal static class PeerConnectionKick
{
    public static async Task TryKickAsync(
        AdbClient adb,
        string serial,
        string forwardSpec,
        int? knownPort,
        TimeSpan? budget = null)
    {
        var maxBudget = budget ?? TimeSpan.FromMilliseconds(900);
        using var budgetCts = new CancellationTokenSource(maxBudget);

        int? portToRemove = null;
        try
        {
            int port;
            if (knownPort is int existing)
            {
                port = existing;
            }
            else
            {
                port = await adb.CreateForwardAsync(serial, forwardSpec, budgetCts.Token).ConfigureAwait(false);
                portToRemove = port;
            }

            using (var tcp = new TcpClient { NoDelay = true })
            {
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(budgetCts.Token);
                connectCts.CancelAfter(TimeSpan.FromMilliseconds(450));
                try
                {
                    await tcp.ConnectAsync(IPAddress.Loopback, port, connectCts.Token).ConfigureAwait(false);
                    // 让对端完成 accept 并进入写 READY / read 状态，再优雅关闭发送端
                    await Task.Delay(80, budgetCts.Token).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // 连接被拒或已断也属于结束信号，继续关闭兜底。
                }
            }

            // 关闭套接字后留出短暂时间让 EOF/IOException 经 adbd 到达 Android，再移除 forward。
            try
            {
                await Task.Delay(120, budgetCts.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 预算耗尽时仍执行 forward 清理。
            }
        }
        catch (Exception)
        {
            // best-effort 兜底不覆盖主流程异常。
        }
        finally
        {
            if (portToRemove is int tempPort)
            {
                await adb.RemoveForwardQuietlyAsync(serial, tempPort, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }
}
