using FinanceTracker.Api.Services;
using FinanceTracker.Core.Enums;
using FinanceTracker.Core.Interfaces;
using FinanceTracker.Core.Models;
using FinanceTracker.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace FinanceTracker.Tests.Services;

/// <summary>
/// 几百条待同步账单一次推送，以及「回执丢了」之后的自愈（端到端：真实 SyncService + 真实 SyncController + 各自的 SQLite，
/// 中间只替换掉 HTTP 这一层）。
///
/// 线上事故：手机上 500 多条待同步账单，推送接口逐条处理要 200 秒，手机 100 秒就超时放弃——云端其实处理完了，
/// 手机却没收到回执，账单一直停在「待同步」，下次再推同样超时。
/// 推送改成批处理之后单次推送只要一两秒，不会再超时；但「回执丢了」仍可能发生（网络抖动、App 被系统杀掉），
/// 这里守住它的自愈：重推同一批账单时云端已有、且云端的版本更晚，于是以云端版本回给手机，
/// 手机把它们标成已同步，云端不产生重复账单。
/// </summary>
public sealed class SyncPushRecoveryTests
{
    /// <summary>比一批（200 条）多，覆盖分批提交</summary>
    private const int BillCount = BillPushProcessor.BatchSize * 2 + 50;

    private static async Task AddBillsAsync(SyncDevice device, int count)
    {
        for (var i = 0; i < count; i++)
        {
            await device.AddBillAsync(amount: 1m + i);
        }
    }

    private static async Task<Dictionary<Guid, DateTime>> CloudBillStampsAsync(FakeCloud cloud)
    {
        await using var context = cloud.CreateContext();
        return await context.Bills.AsNoTracking().IgnoreQueryFilters().ToDictionaryAsync(bill => bill.Id, bill => bill.UpdatedAt);
    }

    private static Task<Dictionary<Guid, DateTime>> LocalBillStampsAsync(SyncDevice device) =>
        device.Db.Context.Bills.AsNoTracking().IgnoreQueryFilters().ToDictionaryAsync(bill => bill.Id, bill => bill.UpdatedAt);

    private static Task<int> LocalBillCountAsync(SyncDevice device, SyncStatus status) =>
        device.Db.Context.Bills.IgnoreQueryFilters().CountAsync(bill => bill.SyncStatus == status);

    [Fact]
    public async Task 手机有几百条待同步账单_一次同步全部推到云端_另一台设备能拉到全部()
    {
        await using var cloud = await FakeCloud.CreateAsync();
        await using var phone = await cloud.AddDeviceAsync();
        await using var tablet = await cloud.AddDeviceAsync();
        await AddBillsAsync(phone, BillCount);

        var pushed = await phone.Sync.SyncBillsAsync(phone.UserId);

        Assert.True(pushed.Success, pushed.ErrorMessage);
        Assert.Equal(0, pushed.FailedCount);
        Assert.Equal(BillCount, (await CloudBillStampsAsync(cloud)).Count);
        Assert.Equal(0, await LocalBillCountAsync(phone, SyncStatus.Pending));
        Assert.Equal(BillCount, await LocalBillCountAsync(phone, SyncStatus.Synced));

        var pulled = await tablet.Sync.SyncBillsAsync(tablet.UserId);

        Assert.True(pulled.Success, pulled.ErrorMessage);
        Assert.Equal(BillCount, await tablet.Db.Context.Bills.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task 推送回执在路上丢了_云端其实已处理完_再同步一次就自愈_不产生重复账单()
    {
        await using var cloud = await FakeCloud.CreateAsync();
        var localDatabase = await SqliteTestDatabase.CreateAsync(cloud.Account.PhoneNumber);
        var client = new LostPushResponseClient(new DirectCloudSyncClient(cloud, cloud.AccountId), lostPushes: 1);
        await using var phone = new SyncDevice(localDatabase, client);
        await AddBillsAsync(phone, BillCount);

        // 第一次同步：云端把账单全部处理完了，回执却丢了——手机上看到的就是线上那条 TaskCanceledException，账单仍是「待同步」
        var first = await phone.Sync.SyncBillsAsync(phone.UserId);

        Assert.False(first.Success);
        Assert.False(string.IsNullOrWhiteSpace(first.ErrorMessage));
        Assert.Equal(1, client.LostPushes);
        Assert.Equal(BillCount, (await CloudBillStampsAsync(cloud)).Count);
        Assert.Equal(BillCount, await LocalBillCountAsync(phone, SyncStatus.Pending));

        // 第二次同步（在「我的」页再点一次「同步云端」）：同样的账单再推一遍，云端已有且版本更晚 → 以云端版本回给手机
        var second = await phone.Sync.SyncBillsAsync(phone.UserId);

        Assert.True(second.Success, second.ErrorMessage);
        Assert.Equal(0, second.FailedCount);
        Assert.Equal(1, client.LostPushes);
        Assert.Equal(0, await LocalBillCountAsync(phone, SyncStatus.Pending));
        Assert.Equal(0, await LocalBillCountAsync(phone, SyncStatus.Failed));
        Assert.Equal(BillCount, await LocalBillCountAsync(phone, SyncStatus.Synced));

        // 云端没有重复；手机上的账单与云端同一个版本（更新时间一致），之后不会再被当成「有改动」重推
        var cloudStamps = await CloudBillStampsAsync(cloud);
        Assert.Equal(BillCount, cloudStamps.Count);
        Assert.Equal(cloudStamps, await LocalBillStampsAsync(phone));
    }

    [Fact]
    public async Task 自愈之后再同步_账单没有改动_不会再被重推()
    {
        await using var cloud = await FakeCloud.CreateAsync();
        var localDatabase = await SqliteTestDatabase.CreateAsync(cloud.Account.PhoneNumber);
        var client = new LostPushResponseClient(new DirectCloudSyncClient(cloud, cloud.AccountId), lostPushes: 1);
        await using var phone = new SyncDevice(localDatabase, client);
        await AddBillsAsync(phone, 30);

        await phone.Sync.SyncBillsAsync(phone.UserId); // 回执丢了
        await phone.Sync.SyncBillsAsync(phone.UserId); // 自愈
        var pushesBefore = client.PushedBillCount;

        var third = await phone.Sync.SyncBillsAsync(phone.UserId);

        Assert.True(third.Success, third.ErrorMessage);
        Assert.Equal(pushesBefore, client.PushedBillCount);
    }
}

/// <summary>
/// 装饰器：前 <c>lostPushes</c> 次账单推送「云端处理完了、回执却丢了」——先把推送交给云端（云端照常处理并落库），
/// 再抛出客户端超时的异常，与线上手机收到的 <see cref="TaskCanceledException"/>（net_http_request_timedout）一致。
/// 其余调用原样转发。
/// </summary>
internal sealed class LostPushResponseClient(ICloudSyncClient inner, int lostPushes) : ICloudSyncClient
{
    private int _lostPushes;
    private int _pushedBillCount;

    /// <summary>已经丢掉的回执次数</summary>
    public int LostPushes => _lostPushes;

    /// <summary>手机一共推送过多少条账单（含回执丢了的那几次）</summary>
    public int PushedBillCount => _pushedBillCount;

    public Task<Guid?> GetCloudUserIdAsync(CancellationToken cancellationToken = default) =>
        inner.GetCloudUserIdAsync(cancellationToken);

    public async Task<SyncPushResponse> PushBillsAsync(Guid userId, IReadOnlyList<BillSyncDto> bills, CancellationToken cancellationToken = default)
    {
        _pushedBillCount += bills.Count;
        var response = await inner.PushBillsAsync(userId, bills, cancellationToken);

        if (_lostPushes < lostPushes)
        {
            _lostPushes++;
            throw new TaskCanceledException("net_http_request_timedout, 100");
        }

        return response;
    }

    public Task<List<BillSyncDto>> PullBillsAsync(Guid userId, DateTime? since = null, CancellationToken cancellationToken = default) =>
        inner.PullBillsAsync(userId, since, cancellationToken);

    public Task<CategorySyncPushResponse> PushCategoriesAsync(Guid userId, IReadOnlyList<CategorySyncDto> categories, CancellationToken cancellationToken = default) =>
        inner.PushCategoriesAsync(userId, categories, cancellationToken);

    public Task<List<CategorySyncDto>> PullCategoriesAsync(Guid userId, DateTime? since = null, CancellationToken cancellationToken = default) =>
        inner.PullCategoriesAsync(userId, since, cancellationToken);

    public Task<PaymentChannelSyncPushResponse> PushPaymentChannelsAsync(Guid userId, IReadOnlyList<PaymentChannelSyncDto> channels, CancellationToken cancellationToken = default) =>
        inner.PushPaymentChannelsAsync(userId, channels, cancellationToken);

    public Task<List<PaymentChannelSyncDto>> PullPaymentChannelsAsync(Guid userId, DateTime? since = null, CancellationToken cancellationToken = default) =>
        inner.PullPaymentChannelsAsync(userId, since, cancellationToken);

    public Task<LedgerSyncPushResponse> PushLedgersAsync(Guid userId, IReadOnlyList<LedgerSyncDto> ledgers, CancellationToken cancellationToken = default) =>
        inner.PushLedgersAsync(userId, ledgers, cancellationToken);

    public Task<List<LedgerSyncDto>> PullLedgersAsync(Guid userId, DateTime? since = null, CancellationToken cancellationToken = default) =>
        inner.PullLedgersAsync(userId, since, cancellationToken);

    public Task<List<LedgerMemberSyncDto>> PullLedgerMembersAsync(Guid userId, DateTime? since = null, CancellationToken cancellationToken = default) =>
        inner.PullLedgerMembersAsync(userId, since, cancellationToken);
}
