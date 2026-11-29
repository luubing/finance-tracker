using System.Security.Claims;
using FinanceTracker.Api.Controllers;
using FinanceTracker.Api.Services;
using FinanceTracker.Core.Entities;
using FinanceTracker.Core.Enums;
using FinanceTracker.Core.Models;
using FinanceTracker.Core.Services;
using FinanceTracker.Infrastructure.Data;
using FinanceTracker.Tests.TestSupport;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Xunit;
using Xunit.Abstractions;

namespace FinanceTracker.Tests.Services;

/// <summary>
/// 云端同步推送（<c>POST /api/sync/push</c>：手机点「同步云端」时把待同步账单一次推上来）。
///
/// 背景：推送曾经逐条处理账单，每条要与数据库往返 6 次以上（账本 / 分类 / 支付渠道的存在性校验各 1 次、账本写权限校验 1 次、
/// 查云端旧版本 1 次、保存 1 次）。云端数据库每次往返约 60 毫秒，线上实测每条账单 361 毫秒：
/// 556 条账单要 200 秒，客户端 100 秒的请求超时一到就放弃（服务端却继续处理完了，手机收不到回执，下次再推还是超时，永远同步不上）。
/// 现在改成：引用与写权限按「不同的账本 / 分类 / 支付渠道」去重校验、云端旧版本按批一次查出、账单按批提交。
///
/// 这里守住两件事：
/// 1. 语义不变——后写入优先的裁决、以 JWT 为准的归属、缺失引用的补建、共享账本写权限、软删除的云端账单、部分失败只影响那一条；
/// 2. 数据库往返次数不再随账单条数成倍增长（往返次数 = 耗时）。
///
/// 使用真实 SQLite + 迁移（外键约束开启），云端账号就是测试库里的默认用户（等价于 JWT 里的用户）；
/// 在同一条连接上另建带拦截器的上下文来数命令、模拟数据库拒绝某几条账单。
/// </summary>
public sealed class SyncPushBatchTests : IAsyncLifetime
{
    /// <summary>每批提交的账单条数</summary>
    private const int ChunkSize = BillPushProcessor.BatchSize;

    private const decimal PoisonAmount = PoisonRowInterceptor.PoisonAmount;

    private readonly ITestOutputHelper _output;
    private SqliteTestDatabase _cloud = null!;
    private Ledger _ledger = null!;

    public SyncPushBatchTests(ITestOutputHelper output)
    {
        _output = output;
    }

    public async Task InitializeAsync()
    {
        _cloud = await SqliteTestDatabase.CreateAsync();
        _ledger = await _cloud.GetDefaultLedgerAsync();
    }

    public async Task DisposeAsync() => await _cloud.DisposeAsync();

    // ───────────────────────── 测试辅助 ─────────────────────────

    private Guid AccountId => _cloud.User.Id;

    /// <summary>在测试库的同一条连接上另建一个带拦截器的上下文（看到的是同一份数据；等价于"每个 HTTP 请求一个 Scope"）</summary>
    private ApplicationDbContext CreateContext(params IInterceptor[] interceptors) => new(
        new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(_cloud.Connection, b => b.MigrationsAssembly("FinanceTracker.Infrastructure.Sqlite"))
            .AddInterceptors(interceptors)
            .Options);

    private SyncController CreateController(ApplicationDbContext context, Guid? asUser = null, ILogger<SyncController>? logger = null) =>
        new(context, new LedgerMemberService(context), logger)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        new[] { new Claim(ClaimTypes.NameIdentifier, (asUser ?? AccountId).ToString()) },
                        "test"))
                }
            }
        };

    private static SyncPushResponse ResponseOf(IActionResult result) =>
        Assert.IsType<SyncPushResponse>(Assert.IsType<OkObjectResult>(result).Value);

    /// <summary>用一个全新的上下文（等于一个新请求）推送，可带拦截器</summary>
    private async Task<SyncPushResponse> PushAsync(IEnumerable<BillSyncDto> bills, params IInterceptor[] interceptors)
    {
        await using var context = CreateContext(interceptors);
        return await PushAsync(context, bills);
    }

    private async Task<SyncPushResponse> PushAsync(ApplicationDbContext context, IEnumerable<BillSyncDto> bills, Guid? asUser = null) =>
        ResponseOf(await CreateController(context, asUser).Push(new SyncPushRequest { Bills = bills.ToList() }));

    /// <summary>一条合法的、引用云端已有预设分类 / 渠道和默认账本的账单推送（UpdatedAt 默认是现在）</summary>
    private BillSyncDto NewDto(decimal amount = 10m, int minute = 0, DateTime? updatedAt = null)
    {
        var stamp = updatedAt ?? DateTime.UtcNow;
        return new BillSyncDto
        {
            Id = Guid.NewGuid(),
            UserId = AccountId,
            Amount = amount,
            Type = BillType.Expense,
            CategoryId = _cloud.ExpenseCategory.Id,
            CategoryName = _cloud.ExpenseCategory.Name,
            CategoryIsPreset = true,
            PaymentChannelId = _cloud.Channel.Id,
            PaymentChannelName = _cloud.Channel.Name,
            PaymentChannelIsPreset = true,
            LedgerId = _ledger.Id,
            LedgerName = _ledger.Name,
            LedgerIcon = _ledger.Icon,
            TransactionTime = new DateTime(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc).AddMinutes(minute),
            Note = "同步推送测试",
            Source = BillSource.Manual,
            SyncStatus = SyncStatus.Pending,
            CreatedAt = stamp,
            UpdatedAt = stamp
        };
    }

    /// <summary>同一个账单的另一个版本（同一个 Id）</summary>
    private BillSyncDto NewVersionOf(BillSyncDto original, decimal amount, DateTime updatedAt)
    {
        var version = NewDto(amount, updatedAt: updatedAt);
        version.Id = original.Id;
        version.TransactionTime = original.TransactionTime;
        return version;
    }

    /// <summary>金额从 1 到 900 循环（避开被模拟拒绝的金额），交易时间按下标错开分钟</summary>
    private List<BillSyncDto> NewDtos(int count) =>
        Enumerable.Range(0, count).Select(i => NewDto(amount: 1m + i % 900, minute: i)).ToList();

    private IQueryable<Bill> CloudBills => _cloud.Context.Bills.AsNoTracking().IgnoreQueryFilters();

    private Task<Bill> CloudBillAsync(Guid id) => CloudBills.SingleAsync(b => b.Id == id);

    private Task<int> CountBillsAsync() => CloudBills.CountAsync();

    /// <summary>另一个用户，名下有一个账本；<paramref name="role"/> 不为空时，把云端账号加为该账本的生效成员</summary>
    private async Task<Ledger> CreateOthersLedgerAsync(LedgerMemberRole? role)
    {
        var owner = await _cloud.CreateUserAsync("13900139000");
        var shared = await _cloud.CreateLedgerAsync(owner.Id, "别人的账本");
        if (role != null)
        {
            _cloud.Context.LedgerMembers.Add(new LedgerMember
            {
                LedgerId = shared.Id,
                UserId = AccountId,
                Role = role.Value,
                Status = LedgerMemberStatus.Active
            });
            await _cloud.Context.SaveChangesAsync();
        }

        return shared;
    }

    private void PointAt(IEnumerable<BillSyncDto> bills, Ledger ledger)
    {
        foreach (var bill in bills)
        {
            bill.LedgerId = ledger.Id;
            bill.LedgerName = ledger.Name;
            bill.LedgerIcon = ledger.Icon;
        }
    }

    // ───────────────────────── 后写入优先的裁决 ─────────────────────────

    [Fact]
    public async Task 推送新账单_云端创建_归属推送者而不是账单自报的用户()
    {
        var dto = NewDto(amount: 25.5m);
        dto.UserId = Guid.NewGuid(); // 客户端自报的用户 Id（别人的）：服务端必须以 JWT 为准
        dto.Note = "午饭";
        dto.Source = BillSource.Import;

        var response = await PushAsync([dto]);

        var item = Assert.Single(response.Results);
        Assert.Equal(dto.Id, item.BillId);
        Assert.Equal("pushed", item.Action);
        Assert.Null(item.AuthoritativeBill);
        Assert.Null(item.Error);
        Assert.Equal(1, response.SyncedCount);
        Assert.Equal(0, response.FailedCount);

        var row = await CloudBillAsync(dto.Id);
        Assert.Equal(AccountId, row.UserId);
        Assert.Equal(SyncStatus.Synced, row.SyncStatus);
        Assert.Equal(25.5m, row.Amount);
        Assert.Equal(BillType.Expense, row.Type);
        Assert.Equal(dto.CategoryId, row.CategoryId);
        Assert.Equal(dto.PaymentChannelId, row.PaymentChannelId);
        Assert.Equal(_ledger.Id, row.LedgerId);
        Assert.Equal("午饭", row.Note);
        Assert.Equal(BillSource.Import, row.Source);
        Assert.Equal(dto.TransactionTime.Ticks, row.TransactionTime.Ticks);
        Assert.False(row.IsDeleted);
    }

    [Fact]
    public async Task 推送比云端新的版本_覆盖云端并标记已同步()
    {
        var original = NewDto(amount: 10m);
        await PushAsync([original]);

        var edited = NewVersionOf(original, amount: 88m, updatedAt: DateTime.UtcNow.AddHours(1));
        edited.Note = "改过的备注";
        var response = await PushAsync([edited]);

        var item = Assert.Single(response.Results);
        Assert.Equal("pushed", item.Action);
        Assert.Equal(1, response.SyncedCount);
        Assert.Equal(0, response.FailedCount);

        Assert.Equal(1, await CountBillsAsync());
        var row = await CloudBillAsync(original.Id);
        Assert.Equal(88m, row.Amount);
        Assert.Equal("改过的备注", row.Note);
        Assert.Equal(SyncStatus.Synced, row.SyncStatus);
    }

    [Fact]
    public async Task 推送与云端同一时刻的版本_也采用推送的版本()
    {
        // 「本地版本更新或相同 → 用本地数据覆盖云端」：边界是 >=，相同时刻也覆盖
        var original = NewDto(amount: 10m);
        await PushAsync([original]);
        var cloudStamp = new DateTime(2026, 3, 2, 12, 0, 0, DateTimeKind.Utc);
        await _cloud.Context.Bills.IgnoreQueryFilters()
            .Where(b => b.Id == original.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(b => b.UpdatedAt, cloudStamp));

        var sameStamp = NewVersionOf(original, amount: 33m, updatedAt: cloudStamp);
        var response = await PushAsync([sameStamp]);

        Assert.Equal("pushed", Assert.Single(response.Results).Action);
        Assert.Equal(33m, (await CloudBillAsync(original.Id)).Amount);
    }

    [Fact]
    public async Task 推送比云端旧的版本_云端不变_返回云端的权威数据让客户端采用()
    {
        var original = NewDto(amount: 10m);
        await PushAsync([original]); // 云端落库时盖章 UpdatedAt = 服务端现在

        var stale = NewVersionOf(original, amount: 77m, updatedAt: DateTime.UtcNow.AddHours(-1));
        var response = await PushAsync([stale]);

        var item = Assert.Single(response.Results);
        Assert.Equal("pulled", item.Action);
        Assert.Null(item.Error);
        Assert.NotNull(item.AuthoritativeBill);
        Assert.Equal(original.Id, item.AuthoritativeBill!.Id);
        Assert.Equal(10m, item.AuthoritativeBill.Amount);
        Assert.Equal(1, response.SyncedCount); // 「采用云端版本」也算这条账单处理完了
        Assert.Equal(0, response.FailedCount);

        Assert.Equal(10m, (await CloudBillAsync(original.Id)).Amount);
    }

    // ───────────────────────── 软删除的云端账单 ─────────────────────────

    [Fact]
    public async Task 云端账单已软删除_推送更新的版本_覆盖它而不是当成新账单撞主键()
    {
        var original = NewDto(amount: 10m);
        await PushAsync([original]);
        await _cloud.Context.Bills.IgnoreQueryFilters()
            .Where(b => b.Id == original.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(b => b.IsDeleted, true));

        var revived = NewVersionOf(original, amount: 12m, updatedAt: DateTime.UtcNow.AddHours(1));
        var response = await PushAsync([revived]);

        Assert.Equal("pushed", Assert.Single(response.Results).Action);
        Assert.Equal(1, await CountBillsAsync());
        var row = await CloudBillAsync(original.Id);
        Assert.False(row.IsDeleted);
        Assert.Equal(12m, row.Amount);
    }

    [Fact]
    public async Task 云端账单已软删除_推送更旧的版本_返回云端数据_仍是已删除()
    {
        var original = NewDto(amount: 10m);
        await PushAsync([original]);
        await _cloud.Context.Bills.IgnoreQueryFilters()
            .Where(b => b.Id == original.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(b => b.IsDeleted, true));

        var stale = NewVersionOf(original, amount: 12m, updatedAt: DateTime.UtcNow.AddHours(-1));
        var response = await PushAsync([stale]);

        var item = Assert.Single(response.Results);
        Assert.Equal("pulled", item.Action);
        Assert.True(item.AuthoritativeBill!.IsDeleted);
        Assert.True((await CloudBillAsync(original.Id)).IsDeleted);
    }

    [Fact]
    public async Task 推送本地已软删除的新账单_云端以已删除状态落库()
    {
        var dto = NewDto();
        dto.IsDeleted = true;

        var response = await PushAsync([dto]);

        Assert.Equal("pushed", Assert.Single(response.Results).Action);
        Assert.True((await CloudBillAsync(dto.Id)).IsDeleted);
    }

    // ───────────────────────── 结果与请求对齐 ─────────────────────────

    [Fact]
    public async Task 一批里新建_覆盖_采用云端_失败各一条_结果顺序与请求一致_计数口径正确()
    {
        var olderA = NewDto(amount: 1m, minute: 1);
        var olderB = NewDto(amount: 2m, minute: 2);
        await PushAsync([olderA, olderB]);

        // 一个 Id 已被别的用户占用的账单：数据库唯一约束拒绝，只会让这一条失败
        var other = await _cloud.CreateUserAsync("13900139000");
        var occupiedId = Guid.NewGuid();
        _cloud.Context.Bills.Add(new Bill
        {
            Id = occupiedId,
            UserId = other.Id,
            Amount = 1m,
            Type = BillType.Expense,
            CategoryId = _cloud.ExpenseCategory.Id,
            PaymentChannelId = _cloud.Channel.Id,
            TransactionTime = new DateTime(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc),
            Source = BillSource.Manual
        });
        await _cloud.Context.SaveChangesAsync();

        var fresh = NewDto(amount: 3m, minute: 3);
        var staleA = NewVersionOf(olderA, amount: 11m, updatedAt: DateTime.UtcNow.AddHours(-1));
        var clash = NewDto(amount: 4m, minute: 4);
        clash.Id = occupiedId;
        var newerB = NewVersionOf(olderB, amount: 22m, updatedAt: DateTime.UtcNow.AddHours(1));

        var response = await PushAsync([fresh, staleA, clash, newerB]);

        Assert.Equal([fresh.Id, olderA.Id, occupiedId, olderB.Id], response.Results.Select(r => r.BillId));
        Assert.Equal(["pushed", "pulled", "failed", "pushed"], response.Results.Select(r => r.Action));
        Assert.Equal(3, response.SyncedCount);
        Assert.Equal(1, response.FailedCount);

        var failed = response.Results[2];
        Assert.Contains("数据已存在", failed.Error);
        Assert.Null(failed.AuthoritativeBill);

        // 失败的只影响它自己：别人的账单原样保留，其余三条各按各的裁决落库
        var occupied = await CloudBillAsync(occupiedId);
        Assert.Equal(other.Id, occupied.UserId);
        Assert.Equal(1m, occupied.Amount);
        Assert.Equal(3m, (await CloudBillAsync(fresh.Id)).Amount);
        Assert.Equal(1m, (await CloudBillAsync(olderA.Id)).Amount);
        Assert.Equal(22m, (await CloudBillAsync(olderB.Id)).Amount);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(ChunkSize)]
    [InlineData(ChunkSize + 1)]
    [InlineData(ChunkSize * 2 + 57)]
    public async Task 推送各种条数_全部入库_结果与请求一一对齐(int count)
    {
        var dtos = NewDtos(count);

        var response = await PushAsync(dtos);

        Assert.Equal(dtos.Select(d => d.Id), response.Results.Select(r => r.BillId));
        Assert.All(response.Results, item => Assert.Equal("pushed", item.Action));
        Assert.Equal(count, response.SyncedCount);
        Assert.Equal(0, response.FailedCount);
        Assert.Equal(count, await CountBillsAsync());
        Assert.Equal(count, await CloudBills.Select(b => b.Id).Distinct().CountAsync());
        Assert.All(await CloudBills.ToListAsync(), row => Assert.Equal(AccountId, row.UserId));
    }

    [Fact]
    public async Task 推送空列表或空请求_什么都不做_正常返回()
    {
        var counter = new CommandCounter();
        await using var context = CreateContext(counter);
        var controller = CreateController(context);

        var emptyList = ResponseOf(await controller.Push(new SyncPushRequest { Bills = [] }));
        var noRequest = ResponseOf(await controller.Push(null!));

        Assert.All(new[] { emptyList, noRequest }, response =>
        {
            Assert.Empty(response.Results);
            Assert.Equal(0, response.SyncedCount);
            Assert.Equal(0, response.FailedCount);
        });
        Assert.Equal(0, counter.Count);
        Assert.Equal(0, await CountBillsAsync());
    }

    // ───────────────────────── 同一请求里 Id 相同的账单 ─────────────────────────

    [Fact]
    public async Task 同一请求里出现相同Id的两条账单_后一条版本更新_覆盖前一条()
    {
        var first = NewDto(amount: 10m);
        var second = NewVersionOf(first, amount: 20m, updatedAt: DateTime.UtcNow.AddHours(1));

        var response = await PushAsync([first, second]);

        Assert.Equal(["pushed", "pushed"], response.Results.Select(r => r.Action));
        Assert.Equal(1, await CountBillsAsync());
        Assert.Equal(20m, (await CloudBillAsync(first.Id)).Amount);
    }

    [Fact]
    public async Task 同一请求里出现相同Id的两条账单_后一条版本更旧_采用云端已有的那条()
    {
        var first = NewDto(amount: 10m);
        var second = NewVersionOf(first, amount: 20m, updatedAt: DateTime.UtcNow.AddHours(-1));

        var response = await PushAsync([first, second]);

        Assert.Equal(["pushed", "pulled"], response.Results.Select(r => r.Action));
        Assert.Equal(10m, response.Results[1].AuthoritativeBill!.Amount);
        Assert.Equal(1, await CountBillsAsync());
        Assert.Equal(10m, (await CloudBillAsync(first.Id)).Amount);
    }

    // ───────────────────────── 缺失引用的补建 ─────────────────────────

    [Fact]
    public async Task 账本在云端不存在_按账单携带的信息补建为推送者名下的账本_多条账单共用一个()
    {
        var missingLedgerId = Guid.NewGuid();
        var dtos = NewDtos(5);
        foreach (var dto in dtos)
        {
            dto.LedgerId = missingLedgerId;
            dto.LedgerName = "补建的账本";
            dto.LedgerIcon = "mdi-wallet";
        }

        var response = await PushAsync(dtos);

        Assert.Equal(5, response.SyncedCount);
        Assert.Equal(0, response.FailedCount);
        var ledger = await _cloud.Context.Ledgers.AsNoTracking().IgnoreQueryFilters().SingleAsync(l => l.Id == missingLedgerId);
        Assert.Equal(AccountId, ledger.UserId);
        Assert.Equal("补建的账本", ledger.Name);
        Assert.Equal("mdi-wallet", ledger.Icon);
        Assert.Equal(5, await CloudBills.CountAsync(b => b.LedgerId == missingLedgerId));
    }

    [Fact]
    public async Task 补建引用时名称留空_使用默认名称和图标()
    {
        var dto = NewDto();
        dto.LedgerId = Guid.NewGuid();
        dto.LedgerName = null;
        dto.LedgerIcon = null;
        dto.CategoryId = Guid.NewGuid();
        dto.CategoryName = "  ";
        dto.CategoryIcon = null;
        dto.CategoryIsPreset = false;
        dto.PaymentChannelId = Guid.NewGuid();
        dto.PaymentChannelName = null;
        dto.PaymentChannelIcon = null;
        dto.PaymentChannelIsPreset = false;

        var response = await PushAsync([dto]);

        Assert.Equal(0, response.FailedCount);
        var ledger = await _cloud.Context.Ledgers.AsNoTracking().IgnoreQueryFilters().SingleAsync(l => l.Id == dto.LedgerId);
        Assert.Equal("未命名账本", ledger.Name);
        Assert.Equal("mdi-book", ledger.Icon);
        var category = await _cloud.Context.Categories.AsNoTracking().IgnoreQueryFilters().SingleAsync(c => c.Id == dto.CategoryId);
        Assert.Equal("未命名分类", category.Name);
        Assert.Equal("mdi-tag", category.Icon);
        Assert.Equal(BillType.Expense, category.Type);
        Assert.Equal(99, category.SortOrder);
        Assert.False(category.IsPreset);
        Assert.Equal(AccountId, category.UserId);
        var channel = await _cloud.Context.PaymentChannels.AsNoTracking().IgnoreQueryFilters().SingleAsync(c => c.Id == dto.PaymentChannelId);
        Assert.Equal("未命名渠道", channel.Name);
        Assert.Equal("mdi-credit-card", channel.Icon);
        Assert.Equal(99, channel.SortOrder);
        Assert.False(channel.IsPreset);
        Assert.Equal(AccountId, channel.UserId);
    }

    [Fact]
    public async Task 多条账单引用同一个云端没有的分类和渠道_只补建一份_都是推送者的私有数据()
    {
        var categoryId = Guid.NewGuid();
        var channelId = Guid.NewGuid();
        var dtos = NewDtos(6);
        foreach (var dto in dtos)
        {
            dto.CategoryId = categoryId;
            dto.CategoryName = "补建的分类";
            dto.CategoryIsPreset = true; // 伪造的"我是预设"：服务端不能信（见 SyncTrustBoundaryTests）
            dto.PaymentChannelId = channelId;
            dto.PaymentChannelName = "补建的渠道";
            dto.PaymentChannelIsPreset = true;
        }

        var response = await PushAsync(dtos);

        Assert.Equal(6, response.SyncedCount);
        var category = await _cloud.Context.Categories.AsNoTracking().IgnoreQueryFilters().SingleAsync(c => c.Id == categoryId);
        Assert.Equal("补建的分类", category.Name);
        Assert.False(category.IsPreset);
        Assert.Equal(AccountId, category.UserId);
        var channel = await _cloud.Context.PaymentChannels.AsNoTracking().IgnoreQueryFilters().SingleAsync(c => c.Id == channelId);
        Assert.False(channel.IsPreset);
        Assert.Equal(AccountId, channel.UserId);
    }

    [Fact]
    public async Task 补建某个分类被数据库拒绝_只有引用它的账单失败_补建的其它引用和别的账单不受影响()
    {
        var poisonCategoryId = Guid.NewGuid();
        var goodCategoryId = Guid.NewGuid();
        var dtos = NewDtos(6);
        foreach (var index in new[] { 1, 4 })
        {
            dtos[index].CategoryId = poisonCategoryId;
            dtos[index].CategoryName = PoisonReferenceInterceptor.PoisonName;
        }

        dtos[2].CategoryId = goodCategoryId;
        dtos[2].CategoryName = "能补建的分类";

        await using var context = CreateContext(new PoisonReferenceInterceptor());
        var response = await PushAsync(context, dtos);

        Assert.Equal(["pushed", "failed", "pushed", "pushed", "failed", "pushed"], response.Results.Select(r => r.Action));
        Assert.Equal(4, response.SyncedCount);
        Assert.Equal(2, response.FailedCount);
        Assert.All(new[] { response.Results[1], response.Results[4] }, item => Assert.Equal(PoisonReferenceInterceptor.Message, item.Error));

        Assert.False(await _cloud.Context.Categories.AsNoTracking().IgnoreQueryFilters().AnyAsync(c => c.Id == poisonCategoryId));
        Assert.True(await _cloud.Context.Categories.AsNoTracking().IgnoreQueryFilters().AnyAsync(c => c.Id == goodCategoryId));
        Assert.Equal(4, await CountBillsAsync());
        Assert.False(await CloudBills.AnyAsync(b => b.CategoryId == poisonCategoryId));
    }

    // ───────────────────────── 共享账本的写权限 ─────────────────────────

    [Fact]
    public async Task 只读成员向共享账本推送_该账本的账单全部失败_推到自己账本的照常入库()
    {
        var shared = await CreateOthersLedgerAsync(LedgerMemberRole.Viewer);
        var toShared = NewDtos(3);
        PointAt(toShared, shared);
        var toOwn = NewDtos(2);

        var response = await PushAsync([toShared[0], toOwn[0], toShared[1], toOwn[1], toShared[2]]);

        Assert.Equal(["failed", "pushed", "failed", "pushed", "failed"], response.Results.Select(r => r.Action));
        Assert.Equal(2, response.SyncedCount);
        Assert.Equal(3, response.FailedCount);
        Assert.All(response.Results.Where(r => r.Action == "failed"), item => Assert.Equal("只读成员不能在共享账本中记账", item.Error));
        Assert.Equal(0, await CloudBills.CountAsync(b => b.LedgerId == shared.Id));
        Assert.Equal(2, await CloudBills.CountAsync(b => b.LedgerId == _ledger.Id));
    }

    [Fact]
    public async Task 编辑成员向共享账本推送_成功_账单归属推送者()
    {
        var shared = await CreateOthersLedgerAsync(LedgerMemberRole.Editor);
        var dtos = NewDtos(3);
        PointAt(dtos, shared);

        var response = await PushAsync(dtos);

        Assert.Equal(3, response.SyncedCount);
        Assert.Equal(0, response.FailedCount);
        var rows = await CloudBills.Where(b => b.LedgerId == shared.Id).ToListAsync();
        Assert.Equal(3, rows.Count);
        Assert.All(rows, row => Assert.Equal(AccountId, row.UserId));
    }

    [Fact]
    public async Task 不是成员的用户向别人的账本推送_失败()
    {
        var others = await CreateOthersLedgerAsync(role: null);
        var dtos = NewDtos(2);
        PointAt(dtos, others);

        var response = await PushAsync(dtos);

        Assert.Equal(["failed", "failed"], response.Results.Select(r => r.Action));
        Assert.All(response.Results, item => Assert.Equal("无权向该账本记账", item.Error));
        Assert.Equal(0, await CountBillsAsync());
    }

    [Fact]
    public async Task 账本已软删除_推到它的账单失败_提示账本不存在()
    {
        await _cloud.Context.Ledgers.IgnoreQueryFilters()
            .Where(l => l.Id == _ledger.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.IsDeleted, true));

        var response = await PushAsync(NewDtos(2));

        Assert.All(response.Results, item =>
        {
            Assert.Equal("failed", item.Action);
            Assert.Equal("账本不存在", item.Error);
        });
        Assert.Equal(0, await CountBillsAsync());
    }

    [Fact]
    public async Task 历史账单没有账本_照常推送_账本保持为空()
    {
        var dto = NewDto();
        dto.LedgerId = null;
        dto.LedgerName = null;

        var response = await PushAsync([dto]);

        Assert.Equal("pushed", Assert.Single(response.Results).Action);
        Assert.Null((await CloudBillAsync(dto.Id)).LedgerId);
    }

    [Fact]
    public async Task 账本是空Guid的账单_外键被数据库拒绝_只有它失败()
    {
        var dtos = NewDtos(3);
        dtos[1].LedgerId = Guid.Empty;

        var response = await PushAsync(dtos);

        Assert.Equal(["pushed", "failed", "pushed"], response.Results.Select(r => r.Action));
        Assert.Contains("关联数据不存在", response.Results[1].Error);
        Assert.Equal(2, await CountBillsAsync());
    }

    // ───────────────────────── 往返次数（= 耗时） ─────────────────────────
    //
    // 线上实测：旧的逐条处理每条账单 361 毫秒（6 次往返 × 约 60 毫秒）。云端数据库的往返有网络延迟，
    // 所以守的不是耗时（CI 上计时不稳），而是数据库命令数：它不能再随账单条数成倍增长。

    [Fact]
    public async Task 推送新账单_数据库命令数不再随账单条数成倍增长()
    {
        var count = ChunkSize * 3;
        var counter = new CommandCounter();
        await using var context = CreateContext(counter);

        var response = await PushAsync(context, NewDtos(count));

        Assert.Equal(count, response.SyncedCount);
        var perBill = (double)counter.Count / count;
        _output.WriteLine($"推送 {count} 条新账单 → {counter.Count} 条数据库命令（平均每条 {perBill:F2}；旧的逐条处理每条 6 次以上）");

        // 每条账单最多只剩自己的那一条 INSERT（真实的 PostgreSQL 还会把同一批的 INSERT 合并成一次往返）+ 固定开销
        Assert.True(
            counter.Count <= count + 25,
            $"推送 {count} 条新账单用了 {counter.Count} 条数据库命令，超过「每条一条 INSERT + 固定开销」的上限——往返次数又随条数成倍增长了");
    }

    [Fact]
    public async Task 推送更新的版本_数据库命令数不再随账单条数成倍增长()
    {
        var count = ChunkSize * 3;
        var originals = NewDtos(count);
        await PushAsync(originals);

        var edits = originals
            .Select((original, i) => NewVersionOf(original, amount: 500m + i % 400, updatedAt: DateTime.UtcNow.AddHours(1)))
            .ToList();
        var counter = new CommandCounter();
        await using var context = CreateContext(counter);

        var response = await PushAsync(context, edits);

        Assert.Equal(count, response.SyncedCount);
        Assert.All(response.Results, item => Assert.Equal("pushed", item.Action));
        _output.WriteLine($"推送 {count} 条更新的版本 → {counter.Count} 条数据库命令（平均每条 {(double)counter.Count / count:F2}）");
        Assert.True(
            counter.Count <= count + 25,
            $"覆盖 {count} 条云端账单用了 {counter.Count} 条数据库命令，超过「每条一条 UPDATE + 固定开销」的上限");
        Assert.Equal(500m, (await CloudBillAsync(originals[0].Id)).Amount);
    }

    [Fact]
    public async Task 推送的版本都比云端旧_只读不写_命令数是个位数()
    {
        // 手机上次同步超时、服务端其实已经处理完——这次重推的账单云端都更新：只需要读，不该写任何东西
        var count = ChunkSize * 3;
        var originals = NewDtos(count);
        await PushAsync(originals);

        // 陈旧版本的金额 0.5 不会与 NewDtos 生成的任何金额（1 到 900）重合，落库后能一眼看出有没有被误写
        var staleVersions = originals
            .Select(original => NewVersionOf(original, amount: 0.5m, updatedAt: DateTime.UtcNow.AddHours(-1)))
            .ToList();
        var counter = new CommandCounter();
        await using var context = CreateContext(counter);

        var response = await PushAsync(context, staleVersions);

        Assert.Equal(count, response.SyncedCount);
        Assert.All(response.Results, item => Assert.Equal("pulled", item.Action));
        _output.WriteLine($"重推 {count} 条云端更新的账单 → {counter.Count} 条数据库命令");
        Assert.True(counter.Count <= 25, $"都是「采用云端版本」的 {count} 条账单用了 {counter.Count} 条数据库命令，应当只读、且按批查询");
        Assert.All(await CloudBills.ToListAsync(), row => Assert.NotEqual(0.5m, row.Amount));
    }

    [Fact]
    public async Task 推送的引用校验按不同的账本分类渠道去重_不随账单条数增长()
    {
        // 50 条账单共用同一个账本 / 分类 / 渠道：它们的存在性与写权限只该各校验一次
        var counterFor50 = new CommandCounter();
        await using (var context = CreateContext(counterFor50))
        {
            await PushAsync(context, NewDtos(50));
        }

        await _cloud.Context.Bills.IgnoreQueryFilters().ExecuteDeleteAsync();

        var counterFor150 = new CommandCounter();
        await using (var context = CreateContext(counterFor150))
        {
            await PushAsync(context, NewDtos(150));
        }

        _output.WriteLine($"50 条 → {counterFor50.Count} 条命令；150 条 → {counterFor150.Count} 条命令（每条账单自己一条 INSERT）");
        // 扣掉每条一条的 INSERT 之后，固定开销（引用校验 + 查旧版本）必须相同：多出来的 100 条账单没有带来任何额外的校验
        Assert.Equal(counterFor50.Count - 50, counterFor150.Count - 150);
    }

    [Fact]
    public async Task 推送_保存之后账单不再被变更跟踪器跟踪()
    {
        // 上千条账单每次保存都要遍历全部被跟踪的实体盖时间戳——不摘掉，跟踪器越长越大、越存越慢
        var originals = NewDtos(ChunkSize + 5);
        await using var context = CreateContext();
        await PushAsync(context, originals);
        Assert.Empty(context.ChangeTracker.Entries<Bill>());

        var edits = originals.Select(o => NewVersionOf(o, amount: 5m, updatedAt: DateTime.UtcNow.AddHours(1))).ToList();
        await PushAsync(context, edits);
        Assert.Empty(context.ChangeTracker.Entries<Bill>());
    }

    [Fact]
    public async Task 推送一千条账单_客户端单次同步的上限_一次处理完()
    {
        // 客户端一次同步最多推送 MaxOfflineCacheCount（1000）条待同步账单
        var dtos = NewDtos(1000);
        var counter = new CommandCounter();
        await using var context = CreateContext(counter);

        var response = await PushAsync(context, dtos);

        Assert.Equal(1000, response.SyncedCount);
        Assert.Equal(0, response.FailedCount);
        Assert.Equal(1000, await CountBillsAsync());
        _output.WriteLine($"推送 1000 条新账单 → {counter.Count} 条数据库命令");
        Assert.True(counter.Count <= 1000 + 40);
    }

    // ───────────────────────── 部分失败：数据库拒绝个别账单 ─────────────────────────

    [Fact]
    public async Task 数据库拒绝其中几条新账单_只有它们失败_其余照常入库()
    {
        var dtos = NewDtos(ChunkSize * 2 + 50);

        // 两条坏账单分处不同的批
        const int firstPoisonIndex = 123;
        const int secondPoisonIndex = 300;
        dtos[firstPoisonIndex].Amount = PoisonAmount;
        dtos[secondPoisonIndex].Amount = PoisonAmount;

        var response = await PushAsync(dtos, new PoisonRowInterceptor());

        Assert.Equal(dtos.Count - 2, response.SyncedCount);
        Assert.Equal(2, response.FailedCount);
        Assert.Equal(["failed"], response.Results.Where(r => r.BillId == dtos[firstPoisonIndex].Id).Select(r => r.Action));
        Assert.Equal(["failed"], response.Results.Where(r => r.BillId == dtos[secondPoisonIndex].Id).Select(r => r.Action));
        Assert.All(
            response.Results.Where(r => r.Action == "failed"),
            item => Assert.Equal(PoisonRowInterceptor.Message, item.Error));
        Assert.Equal(dtos.Select(d => d.Id), response.Results.Select(r => r.BillId));

        Assert.Equal(dtos.Count - 2, await CountBillsAsync());
        Assert.False(await CloudBills.AnyAsync(b => b.Amount == PoisonAmount));
    }

    [Fact]
    public async Task 数据库拒绝其中几条更新_只有它们失败_云端保持原样_其余照常覆盖()
    {
        var originals = NewDtos(60);
        await PushAsync(originals);

        var edits = originals
            .Select((o, i) => NewVersionOf(o, amount: 500m + i, updatedAt: DateTime.UtcNow.AddHours(1)))
            .ToList();
        edits[5].Amount = PoisonAmount;
        edits[41].Amount = PoisonAmount;

        var response = await PushAsync(edits, new PoisonRowInterceptor());

        Assert.Equal(58, response.SyncedCount);
        Assert.Equal(2, response.FailedCount);
        Assert.Equal("failed", response.Results[5].Action);
        Assert.Equal("failed", response.Results[41].Action);

        // 失败的两条保持推送前的样子（金额还是第一次推送时的），其余都被覆盖成了新版本
        Assert.Equal(originals[5].Amount, (await CloudBillAsync(originals[5].Id)).Amount);
        Assert.Equal(originals[41].Amount, (await CloudBillAsync(originals[41].Id)).Amount);
        Assert.Equal(500m + 6, (await CloudBillAsync(originals[6].Id)).Amount);
        Assert.Equal(60, await CountBillsAsync());
    }

    [Fact]
    public async Task 有账单被拒绝之后_上下文干净_后面的保存不被连带失败()
    {
        var dtos = NewDtos(30);
        dtos[7].Amount = PoisonAmount;
        await using var context = CreateContext(new PoisonRowInterceptor());

        var response = await PushAsync(context, dtos);
        Assert.Equal(1, response.FailedCount);

        // 失败的账单没有残留在变更跟踪器里——否则之后每一次（哪怕合法的）保存都会带着它再失败一次
        Assert.Empty(context.ChangeTracker.Entries<Bill>());

        var later = await PushAsync(context, [NewDto(amount: 77m)]);
        Assert.Equal(1, later.SyncedCount);
        Assert.Equal(30, await CountBillsAsync());
    }

    // ───────────────────────── 整批失败后：二分查找坏账单 ─────────────────────────
    //
    // 一批（200 条）里有一条被数据库拒绝时，不能让整批陪葬，也不能逐条重试（200 次往返、每次约 60 毫秒）：
    // 对半拆开、逐步定位，保存次数是 O(坏账单数 × log₂批大小)。

    [Fact]
    public async Task 一批里只有一条坏账单_二分定位_保存次数是对数级_不是逐条()
    {
        var poison = new PoisonRowInterceptor();
        var dtos = NewDtos(ChunkSize);
        const int poisonIndex = 137;
        dtos[poisonIndex].Amount = PoisonAmount;

        var response = await PushAsync(dtos, poison);

        Assert.Equal(1, response.FailedCount);
        Assert.Equal("failed", response.Results[poisonIndex].Action);
        Assert.Equal(ChunkSize - 1, await CountBillsAsync());

        // 逐条处理要 200 次保存；二分每拆一层最多试两半，共 1 + 2 × ⌈log₂200⌉ = 17 次
        var maxAttempts = 1 + 2 * (int)Math.Ceiling(Math.Log2(ChunkSize));
        _output.WriteLine($"{ChunkSize} 条里 1 条坏账单：保存 {poison.SaveAttempts} 次（二分上限 {maxAttempts}；逐条处理是 {ChunkSize} 次）");
        Assert.InRange(poison.SaveAttempts, 2, maxAttempts);
    }

    [Fact]
    public async Task 一批更新里只有一条坏账单_同样二分定位()
    {
        var originals = NewDtos(ChunkSize);
        await PushAsync(originals);
        var edits = originals
            .Select((o, i) => NewVersionOf(o, amount: 500m + i % 300, updatedAt: DateTime.UtcNow.AddHours(1)))
            .ToList();
        const int poisonIndex = 61;
        edits[poisonIndex].Amount = PoisonAmount;
        var poison = new PoisonRowInterceptor();

        var response = await PushAsync(edits, poison);

        Assert.Equal(1, response.FailedCount);
        Assert.Equal("failed", response.Results[poisonIndex].Action);
        Assert.Equal(originals[poisonIndex].Amount, (await CloudBillAsync(originals[poisonIndex].Id)).Amount);
        Assert.Equal(500m, (await CloudBillAsync(originals[0].Id)).Amount);
        var maxAttempts = 1 + 2 * (int)Math.Ceiling(Math.Log2(ChunkSize));
        Assert.InRange(poison.SaveAttempts, 2, maxAttempts);
    }

    [Fact]
    public async Task 坏账单散落在各种位置_相邻的_首尾的_跨批的_恰好是它们失败()
    {
        var dtos = NewDtos(ChunkSize * 2 + 50); // 450 条：200 / 200 / 50 三批

        // 0、1：首批开头相邻的两条；99、100：首批对半拆开的分界线两侧；199 / 200：首批最后一条与第二批第一条；449：最后一条
        int[] poisonIndexes = [0, 1, 99, 100, 199, 200, 449];
        foreach (var index in poisonIndexes)
        {
            dtos[index].Amount = PoisonAmount;
        }

        var response = await PushAsync(dtos, new PoisonRowInterceptor());

        var failedIndexes = response.Results
            .Select((item, index) => (item, index))
            .Where(x => x.item.Action == "failed")
            .Select(x => x.index)
            .ToList();
        Assert.Equal(poisonIndexes, failedIndexes);
        Assert.Equal(dtos.Count - poisonIndexes.Length, response.SyncedCount);

        // 入库的正好是没被拒绝的那些：每条账单的交易时间（按下标错开分钟）各不相同，可以逐条对上
        var expectedTicks = Enumerable.Range(0, dtos.Count)
            .Except(poisonIndexes)
            .Select(i => dtos[i].TransactionTime.Ticks)
            .Order()
            .ToList();
        var savedTicks = (await CloudBills.Select(b => b.TransactionTime).ToListAsync()).Select(t => t.Ticks).Order().ToList();
        Assert.Equal(expectedTicks, savedTicks);
    }

    [Fact]
    public async Task 二分边界_各种批大小下坏账单在任意位置_都恰好只有它失败()
    {
        var mismatches = new List<string>();

        // 奇数 / 偶数 / 2 的幂 / 刚好比 2 的幂多一条：拆分点的取整最容易在这些大小上差一条
        foreach (var size in new[] { 1, 2, 3, 4, 5, 7, 8, 9, 16, 17 })
        {
            for (var poisonIndex = 0; poisonIndex < size; poisonIndex++)
            {
                await _cloud.Context.Bills.IgnoreQueryFilters().ExecuteDeleteAsync();

                var dtos = NewDtos(size);
                dtos[poisonIndex].Amount = PoisonAmount;

                var response = await PushAsync(dtos, new PoisonRowInterceptor());
                var saved = await CountBillsAsync();
                var failed = response.Results.Select((item, index) => (item, index))
                    .Where(x => x.item.Action == "failed").Select(x => x.index).ToList();

                if (!failed.SequenceEqual([poisonIndex]) || response.SyncedCount != size - 1 || saved != size - 1)
                {
                    mismatches.Add($"批大小 {size}、坏账单在第 {poisonIndex} 条：失败下标 [{string.Join(",", failed)}]，成功 {response.SyncedCount}，入库 {saved}");
                }
            }
        }

        Assert.Empty(mismatches);
    }

    [Fact]
    public async Task 整批都被拒绝_逐条失败_保存次数是二叉树的节点数()
    {
        var poison = new PoisonRowInterceptor();
        var dtos = NewDtos(7);
        foreach (var dto in dtos)
        {
            dto.Amount = PoisonAmount;
        }

        var response = await PushAsync(dtos, poison);

        Assert.Equal(0, response.SyncedCount);
        Assert.Equal(7, response.FailedCount);
        Assert.Equal(0, await CountBillsAsync());

        // 极端情形的代价：每一层拆开的两半都失败，7 个叶子的二叉树共 2 × 7 − 1 = 13 个节点、每个保存一次。
        // 守住它，是为了日后改拆分策略时不会悄悄把极端情形的代价推高
        Assert.Equal(2 * dtos.Count - 1, poison.SaveAttempts);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task 偶发的整批失败_账单本身没问题_重试后全部入库_不会被误判成失败(int failFirst)
    {
        // 死锁 / 连接闪断这类失败，重试就好了。不能把没毛病的账单误记成失败（客户端会把它们标成 Failed）
        var dtos = NewDtos(ChunkSize);

        var response = await PushAsync(dtos, new FlakyInterceptor(failFirst));

        Assert.Equal(dtos.Count, response.SyncedCount);
        Assert.Equal(0, response.FailedCount);
        Assert.All(response.Results, item => Assert.Equal("pushed", item.Action));
        Assert.Equal(dtos.Count, await CountBillsAsync());
        Assert.Equal(dtos.Count, await CloudBills.Select(b => b.Id).Distinct().CountAsync());
    }

    // ───────────────────────── 日志 ─────────────────────────

    [Fact]
    public async Task 全部成功的推送_只记一条汇总日志_带各类条数_批数和耗时()
    {
        var olderA = NewDto(amount: 1m, minute: 1);
        var olderB = NewDto(amount: 2m, minute: 2);
        await PushAsync([olderA, olderB]);

        var logger = new ListLogger<SyncController>();
        await using var context = CreateContext();
        var response = ResponseOf(await CreateController(context, logger: logger).Push(new SyncPushRequest
        {
            Bills =
            [
                NewDto(amount: 3m, minute: 3),
                NewVersionOf(olderA, amount: 11m, updatedAt: DateTime.UtcNow.AddHours(-1)),
                NewVersionOf(olderB, amount: 22m, updatedAt: DateTime.UtcNow.AddHours(1))
            ]
        }));

        Assert.Equal(0, response.FailedCount);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Contains("共 3 条，新建 1 条，覆盖 1 条，采用云端版本 1 条，失败 0 条，分 1 批提交，耗时 ", entry.Message);
    }

    [Fact]
    public async Task 一批里有一条坏账单_日志是一条整批警告加一条该账单的错误_汇总里计入失败()
    {
        var olderA = NewDto(amount: 1m, minute: 1);
        var olderB = NewDto(amount: 2m, minute: 2);
        await PushAsync([olderA, olderB]);

        var poison = NewDto(amount: PoisonAmount, minute: 3);
        var logger = new ListLogger<SyncController>();
        await using var context = CreateContext(new PoisonRowInterceptor());
        var response = ResponseOf(await CreateController(context, logger: logger).Push(new SyncPushRequest
        {
            Bills =
            [
                NewDto(amount: 3m, minute: 4),
                NewVersionOf(olderA, amount: 11m, updatedAt: DateTime.UtcNow.AddHours(-1)),
                poison,
                NewVersionOf(olderB, amount: 22m, updatedAt: DateTime.UtcNow.AddHours(1))
            ]
        }));

        Assert.Equal(1, response.FailedCount);

        // 整批保存失败是一条警告（之后对半拆开定位）；定位到的那条坏账单是一条错误，带上账单 Id 与真实异常，方便线上排查
        var warning = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.Contains("整批保存 4 条账单失败", warning.Message);

        var error = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Error);
        Assert.Contains(poison.Id.ToString(), error.Properties);
        Assert.Equal(PoisonRowInterceptor.Message, error.Exception?.Message);

        var summary = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Information);
        Assert.Contains("共 4 条，新建 1 条，覆盖 1 条，采用云端版本 1 条，失败 1 条，分 1 批提交，耗时 ", summary.Message);
    }

    [Fact]
    public async Task 引用或写权限校验没通过_同一个原因只记一条警告_不按账单条数刷屏()
    {
        var shared = await CreateOthersLedgerAsync(LedgerMemberRole.Viewer);
        var rejected = NewDtos(5);
        PointAt(rejected, shared);
        var accepted = NewDtos(2);

        var logger = new ListLogger<SyncController>();
        await using var context = CreateContext();
        var response = ResponseOf(await CreateController(context, logger: logger).Push(new SyncPushRequest
        {
            Bills = rejected.Concat(accepted).ToList()
        }));

        Assert.Equal(5, response.FailedCount);
        Assert.Equal(2, response.SyncedCount);

        var warning = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.Contains("5 条账单因引用或写权限校验未通过而被拒绝", warning.Message);
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
    }

    [Fact]
    public async Task 坏账单很多_逐条详细记前几条_其余汇总成一条警告_响应里每条仍带着原因()
    {
        // 整批都有毛病的系统性问题（比如每条备注都超长）不能让日志自己刷屏
        var dtos = NewDtos(12);
        foreach (var dto in dtos)
        {
            dto.Amount = PoisonAmount;
        }

        var logger = new ListLogger<SyncController>();
        await using var context = CreateContext(new PoisonRowInterceptor());
        var response = ResponseOf(await CreateController(context, logger: logger).Push(new SyncPushRequest { Bills = dtos }));

        // 对手机的回执不受日志额度影响：12 条各自带着失败原因
        Assert.Equal(12, response.FailedCount);
        Assert.All(response.Results, item =>
        {
            Assert.Equal("failed", item.Action);
            Assert.Equal(PoisonRowInterceptor.Message, item.Error);
        });

        // 日志：只详细记前 MaxDetailedFailureLogs 条（带账单 Id 与异常），其余计数，汇总成一条警告
        var errors = logger.Entries.Where(entry => entry.Level == LogLevel.Error).ToList();
        Assert.Equal(BillPushProcessor.MaxDetailedFailureLogs, errors.Count);
        Assert.Equal(errors.Count, errors.Select(entry => entry.Properties).Distinct().Count());

        var suppressed = Assert.Single(logger.Entries, entry => entry.Message.Contains("条失败没有逐条记录"));
        Assert.Equal(LogLevel.Warning, suppressed.Level);
        Assert.Contains($"另有 {12 - BillPushProcessor.MaxDetailedFailureLogs} 条失败没有逐条记录", suppressed.Message);
        Assert.Contains($"最多逐条记 {BillPushProcessor.MaxDetailedFailureLogs} 条", suppressed.Message);

        // 整批保存失败的那条警告不占额度、也不重复
        Assert.Single(logger.Entries, entry => entry.Message.Contains("整批保存 12 条账单失败"));
    }

    [Fact]
    public async Task 补建不了的引用很多_同样受日志额度限制()
    {
        var limit = BillPushProcessor.MaxDetailedFailureLogs;
        var dtos = NewDtos(limit + 3);
        foreach (var dto in dtos)
        {
            dto.CategoryId = Guid.NewGuid();
            dto.CategoryName = PoisonReferenceInterceptor.PoisonName;
        }

        var logger = new ListLogger<SyncController>();
        await using var context = CreateContext(new PoisonReferenceInterceptor());
        var response = ResponseOf(await CreateController(context, logger: logger).Push(new SyncPushRequest { Bills = dtos }));

        Assert.Equal(dtos.Count, response.FailedCount);
        Assert.All(response.Results, item => Assert.Equal(PoisonReferenceInterceptor.Message, item.Error));

        Assert.Equal(limit, logger.Entries.Count(entry => entry.Message.Contains("补建 Category")));
        var suppressed = Assert.Single(logger.Entries, entry => entry.Message.Contains("条失败没有逐条记录"));
        Assert.Contains("另有 3 条失败没有逐条记录", suppressed.Message);
    }

    [Fact]
    public void 仓库appsettings_json关闭EF的Database_Command日志_保留带异常的Update日志()
    {
        // 失败的保存里 EF 会把整批 INSERT 的完整 SQL（上百条语句、几百行）打进 Database.Command 日志，二分定位一个坏账单要失败
        // 约 9 次保存——线上实测会撞上 journald 的 1000 行 / 30 秒限流，把后面的日志（包括应用自己记的）全吞掉。
        // 绑定到仓库里真实的 appsettings.json 与真实的日志管线：有人删了这个配置，或者把类别名写错，这里会失败
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(RepoRoot.Combine("server/FinanceTracker.Api/appsettings.json"), optional: false)
            .Build();
        var provider = new CategoryRecordingProvider();
        using var factory = LoggerFactory.Create(builder => builder
            .AddConfiguration(configuration.GetSection("Logging"))
            .AddProvider(provider));

        factory.CreateLogger("Microsoft.EntityFrameworkCore.Database.Command").LogError("Failed executing DbCommand");
        factory.CreateLogger("Microsoft.EntityFrameworkCore.Update").LogError("An exception occurred in the database while saving changes");
        factory.CreateLogger("FinanceTracker.Api.Services.BillPushProcessor").LogError("账单保存失败");

        Assert.DoesNotContain("Microsoft.EntityFrameworkCore.Database.Command", provider.Categories);
        Assert.Contains("Microsoft.EntityFrameworkCore.Update", provider.Categories);
        Assert.Contains("FinanceTracker.Api.Services.BillPushProcessor", provider.Categories);
    }

    [Fact]
    public async Task 推送空列表_什么都不记()
    {
        var logger = new ListLogger<SyncController>();
        await using var context = CreateContext();

        ResponseOf(await CreateController(context, logger: logger).Push(new SyncPushRequest { Bills = [] }));

        Assert.Empty(logger.Entries);
    }

    // ───────────────────────── 请求被放弃（客户端超时 / 断开） ─────────────────────────

    [Fact]
    public async Task 请求一开始就已取消_抛出取消异常_什么都不写()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        await using var context = CreateContext();
        var controller = CreateController(context);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            controller.Push(new SyncPushRequest { Bills = NewDtos(10) }, cancellation.Token));

        Assert.Equal(0, await CountBillsAsync());
    }

    [Fact]
    public async Task 处理到一半请求被取消_已保存的批次保留_后面的批次不再开始()
    {
        // 客户端 100 秒超时放弃之后，服务端不该再白白处理剩下的账单；已保存的批次保持保存——重推是幂等的，
        // 下次同步时这些账单云端已有，会以「采用云端版本」回给手机
        using var cancellation = new CancellationTokenSource();
        var interceptor = new CancelInterceptor(cancellation, CancelInterceptor.CancelMode.AfterFirstSave);
        await using var context = CreateContext(interceptor);
        var controller = CreateController(context);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            controller.Push(new SyncPushRequest { Bills = NewDtos(ChunkSize * 2 + 50) }, cancellation.Token));

        Assert.Equal(1, interceptor.SaveAttempts);
        Assert.Equal(ChunkSize, await CountBillsAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 保存的过程中请求被取消_取消照常抛出_不当成坏账单记失败_也不再二分重试(bool wrappedByDriver)
    {
        // 取消发生在数据库调用中途时，驱动可能把它包成别的异常类型——不能因此把没毛病的账单误记成失败，
        // 更不能对着已经没人等的请求再拆开重试一轮又一轮
        using var cancellation = new CancellationTokenSource();
        var interceptor = new CancelInterceptor(cancellation, wrappedByDriver
            ? CancelInterceptor.CancelMode.ThrowWrappedCancellation
            : CancelInterceptor.CancelMode.ThrowCancellation);
        await using var context = CreateContext(interceptor);
        var controller = CreateController(context);

        await Assert.ThrowsAnyAsync<Exception>(() =>
            controller.Push(new SyncPushRequest { Bills = NewDtos(50) }, cancellation.Token));

        Assert.Equal(1, interceptor.SaveAttempts);
        Assert.Equal(0, await CountBillsAsync());
    }

    /// <summary>记下真正被放行（过了日志级别 / 类别过滤）的日志的类别</summary>
    private sealed class CategoryRecordingProvider : ILoggerProvider
    {
        public List<string> Categories { get; } = new();

        public ILogger CreateLogger(string categoryName) => new RecordingLogger(categoryName, Categories);

        public void Dispose()
        {
        }

        private sealed class RecordingLogger(string category, List<string> sink) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                sink.Add(category);
        }
    }
}
