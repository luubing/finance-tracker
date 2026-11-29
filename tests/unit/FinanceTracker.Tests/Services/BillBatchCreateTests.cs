using System.Data.Common;
using System.Security.Claims;
using System.Text.Json;
using FinanceTracker.Api.Controllers;
using FinanceTracker.Core.Entities;
using FinanceTracker.Core.Enums;
using FinanceTracker.Core.Interfaces;
using FinanceTracker.Core.Services;
using FinanceTracker.Infrastructure.Data;
using FinanceTracker.Tests.TestSupport;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace FinanceTracker.Tests.Services;

/// <summary>
/// 批量创建账单（导入用）。
///
/// 背景：导入曾经逐条调用 <c>CreateBillAsync</c>，每条账单要与数据库往返 6 次以上（4 次存在性校验、1 次 INSERT、1 次带 3 个 Include 的回读）。
/// 云端数据库每次往返有网络延迟，上千条账单就拖过了客户端 100 秒的请求超时（真机实测：1403 条账单、耗时 100.1 秒、超时）。
/// 现在改成引用校验按组合去重、账单按批提交、不逐条回读；这里守住三件事：
/// 数据库命令数不再随账单条数成倍增长（往返次数 = 耗时）、入库结果与逐条创建一致、「部分成功」语义不变（一条坏账单不拖累别的）。
///
/// 使用真实 SQLite + 迁移（外键约束开启），并在同一条连接上另建带拦截器的上下文来数命令、模拟数据库拒绝某几条账单。
/// </summary>
public sealed class BillBatchCreateTests : IAsyncLifetime
{
    /// <summary>被模拟的数据库拒绝入库的金额：金额等于它的账单，保存时一定失败</summary>
    private const decimal PoisonAmount = 999.99m;

    private readonly ITestOutputHelper _output;
    private SqliteTestDatabase _db = null!;
    private Ledger _ledger = null!;

    public BillBatchCreateTests(ITestOutputHelper output)
    {
        _output = output;
    }

    public async Task InitializeAsync()
    {
        _db = await SqliteTestDatabase.CreateAsync();
        _ledger = await _db.GetDefaultLedgerAsync();
    }

    public async Task DisposeAsync() => await _db.DisposeAsync();

    // ───────────────────────── 测试替身与辅助 ─────────────────────────

    /// <summary>数数据库命令：每条命令就是一次与数据库的往返</summary>
    private sealed class CommandCounter : DbCommandInterceptor
    {
        private int _count;

        public int Count => _count;

        public void Reset() => Interlocked.Exchange(ref _count, 0);

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Interlocked.Increment(ref _count);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return new ValueTask<InterceptionResult<DbDataReader>>(result);
        }

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            Interlocked.Increment(ref _count);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return new ValueTask<InterceptionResult<int>>(result);
        }

        public override InterceptionResult<object> ScalarExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
        {
            Interlocked.Increment(ref _count);
            return result;
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return new ValueTask<InterceptionResult<object>>(result);
        }
    }

    /// <summary>
    /// 模拟「数据库拒绝某几条账单」（外键 / 约束 / 超长之类）：保存时只要待保存的账单里有金额等于
    /// <see cref="PoisonAmount"/> 的，就抛 <see cref="DbUpdateException"/>——抛出的位置与真实的数据库失败一样，在保存过程之内
    /// </summary>
    private sealed class PoisonRowInterceptor : SaveChangesInterceptor
    {
        public const string Message = "模拟：数据库拒绝了这条账单";

        private int _saveAttempts;

        /// <summary>保存被调用的次数（成功的和被拒绝的都算）。真实的云端数据库里每次保存至少是一次往返，所以它就是耗时的量纲</summary>
        public int SaveAttempts => _saveAttempts;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _saveAttempts);

            var poisoned = eventData.Context!.ChangeTracker.Entries<Bill>()
                .Any(entry => entry.State == EntityState.Added && entry.Entity.Amount == PoisonAmount);

            if (poisoned)
            {
                throw new DbUpdateException(Message);
            }

            return new ValueTask<InterceptionResult<int>>(result);
        }
    }

    /// <summary>
    /// 模拟「偶发的整批失败」（死锁 / 连接闪断之类——账单本身没问题）：前 <c>failFirst</c> 次保存无条件失败，之后一切正常。
    /// 用来确认重试逻辑不会靠「排除法」把没毛病的账单误判成坏账单
    /// </summary>
    private sealed class FlakyInterceptor : SaveChangesInterceptor
    {
        private readonly int _failFirst;
        private int _calls;

        public FlakyInterceptor(int failFirst) => _failFirst = failFirst;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _calls) <= _failFirst)
            {
                throw new DbUpdateException("模拟：偶发失败");
            }

            return new ValueTask<InterceptionResult<int>>(result);
        }
    }

    /// <summary>在测试库的同一条连接上另建一个带拦截器的上下文（看到的是同一份数据）</summary>
    private ApplicationDbContext CreateContext(params IInterceptor[] interceptors) => new(
        new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(_db.Connection, b => b.MigrationsAssembly("FinanceTracker.Infrastructure.Sqlite"))
            .AddInterceptors(interceptors)
            .Options);

    private static BillService CreateService(ApplicationDbContext context) =>
        new(context, NullLogger<BillService>.Instance);

    private Bill NewBill(decimal amount = 10m, Guid? categoryId = null, int minute = 0) => new()
    {
        UserId = _db.User.Id,
        Amount = amount,
        Type = BillType.Expense,
        CategoryId = categoryId ?? _db.ExpenseCategory.Id,
        PaymentChannelId = _db.Channel.Id,
        LedgerId = _ledger.Id,
        TransactionTime = new DateTime(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc).AddMinutes(minute),
        Note = "批量创建测试",
        Source = BillSource.Import
    };

    private List<Bill> NewBills(int count) =>
        Enumerable.Range(0, count).Select(i => NewBill(amount: 1m + i % 900, minute: i)).ToList();

    private Task<int> CountBillsAsync() => _db.Context.Bills.IgnoreQueryFilters().CountAsync();

    // ───────────────────────── 入库结果 ─────────────────────────

    [Fact]
    public async Task 批量创建_入库的字段与逐条创建一致()
    {
        var service = CreateService(_db.Context);

        // 同样的输入：一条走逐条创建，一条走批量创建。交易时间故意用不带 Kind 的墙上时间——两条路径都要按应用时区转成 UTC
        var wallTime = new DateTime(2026, 3, 1, 8, 30, 0, DateTimeKind.Unspecified);
        var single = NewBill(amount: 25.5m);
        single.TransactionTime = wallTime;
        var batched = NewBill(amount: 25.5m);
        batched.TransactionTime = wallTime;

        await service.CreateBillAsync(single);
        var result = await service.CreateBillsAsync([batched]);

        Assert.Equal(1, result.SuccessCount);
        Assert.Empty(result.Failures);
        Assert.NotEqual(Guid.Empty, batched.Id);
        Assert.NotEqual(single.Id, batched.Id);

        var singleRow = await _db.Context.Bills.AsNoTracking().SingleAsync(b => b.Id == single.Id);
        var batchedRow = await _db.Context.Bills.AsNoTracking().SingleAsync(b => b.Id == batched.Id);

        Assert.Equal(singleRow.UserId, batchedRow.UserId);
        Assert.Equal(singleRow.Amount, batchedRow.Amount);
        Assert.Equal(singleRow.Type, batchedRow.Type);
        Assert.Equal(singleRow.CategoryId, batchedRow.CategoryId);
        Assert.Equal(singleRow.PaymentChannelId, batchedRow.PaymentChannelId);
        Assert.Equal(singleRow.LedgerId, batchedRow.LedgerId);
        Assert.Equal(singleRow.Note, batchedRow.Note);
        Assert.Equal(singleRow.Source, batchedRow.Source);
        Assert.Equal(SyncStatus.Pending, batchedRow.SyncStatus);
        Assert.Equal(singleRow.SyncStatus, batchedRow.SyncStatus);
        Assert.Equal(singleRow.TransactionTime.Ticks, batchedRow.TransactionTime.Ticks);
        Assert.False(batchedRow.IsDeleted);
        Assert.NotEqual(default, batchedRow.CreatedAt);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(BillService.BatchSize, 1)]
    [InlineData(BillService.BatchSize + 1, 2)]
    [InlineData(BillService.BatchSize * 2 + 57, 3)]
    public async Task 批量创建_按每批固定条数提交_全部入库(int count, int expectedChunks)
    {
        var logger = new ListLogger<BillService>();
        var service = new BillService(_db.Context, logger);

        var result = await service.CreateBillsAsync(NewBills(count));

        Assert.Equal(count, result.SuccessCount);
        Assert.Empty(result.Failures);
        Assert.Equal(count, await CountBillsAsync());
        Assert.Equal(count, await _db.Context.Bills.IgnoreQueryFilters().Select(b => b.Id).Distinct().CountAsync());

        // 服务端实际用了多久、分几批提交，都记在这一行日志里（导入慢不慢，看它就知道）
        var summary = Assert.Single(logger.Entries, e => e.Message.Contains("批量创建账单："));
        Assert.Contains($"共 {count} 条，成功 {count} 条，失败 0 条，分 {expectedChunks} 批提交，耗时 ", summary.Message);
    }

    [Fact]
    public async Task 批量创建_保存成功后不再被变更跟踪器跟踪()
    {
        // 导入上千条账单时，每次保存都要遍历全部被跟踪的实体盖时间戳——不摘掉，跟踪器越长越大、越存越慢
        var service = CreateService(_db.Context);

        await service.CreateBillsAsync(NewBills(BillService.BatchSize + 5));

        Assert.Empty(_db.Context.ChangeTracker.Entries<Bill>());
    }

    [Fact]
    public async Task 批量创建_空列表什么都不做()
    {
        var counter = new CommandCounter();
        await using var context = CreateContext(counter);

        var result = await CreateService(context).CreateBillsAsync([]);

        Assert.Equal(0, result.SuccessCount);
        Assert.Empty(result.Failures);
        Assert.Equal(0, counter.Count);
        Assert.Equal(0, await CountBillsAsync());
    }

    // ───────────────────────── 往返次数（= 耗时） ─────────────────────────

    [Fact]
    public async Task 批量创建_数据库命令数不再随账单条数成倍增长()
    {
        const int singleCount = 20;
        var batchCount = BillService.BatchSize * 3;

        // 基线：逐条创建，每条账单 6 次往返（4 次存在性校验、1 次 INSERT、1 次带 Include 的回读）
        var singleCounter = new CommandCounter();
        await using (var singleContext = CreateContext(singleCounter))
        {
            var singleService = CreateService(singleContext);
            foreach (var bill in NewBills(singleCount))
            {
                await singleService.CreateBillAsync(bill);
            }
        }

        var batchCounter = new CommandCounter();
        await using (var batchContext = CreateContext(batchCounter))
        {
            var result = await CreateService(batchContext).CreateBillsAsync(NewBills(batchCount));
            Assert.Equal(batchCount, result.SuccessCount);
        }

        var singlePerBill = (double)singleCounter.Count / singleCount;
        var batchPerBill = (double)batchCounter.Count / batchCount;
        _output.WriteLine($"逐条创建：{singleCount} 条账单 → {singleCounter.Count} 条数据库命令（平均每条 {singlePerBill:F2}）");
        _output.WriteLine($"批量创建：{batchCount} 条账单 → {batchCounter.Count} 条数据库命令（平均每条 {batchPerBill:F2}）");

        Assert.True(singlePerBill >= 6, $"逐条创建平均每条账单应有 6 次以上往返，实际 {singlePerBill:F2}——基线变了，这条用例需要重新校准");
        // 批量路径里没有逐条校验、逐条回读：每条账单最多只剩自己的那一条 INSERT（真实的 PostgreSQL 还会把同一批的 INSERT 合并成一次往返）
        Assert.True(
            batchCounter.Count <= batchCount + 20,
            $"批量创建 {batchCount} 条账单用了 {batchCounter.Count} 条数据库命令，超过「每条一条 INSERT + 固定开销」的上限——往返次数又随条数成倍增长了");
        Assert.True(batchPerBill * 3 < singlePerBill, "批量路径平均每条账单的数据库命令数，应该不到逐条路径的 1/3");
    }

    // ───────────────────────── 引用校验 ─────────────────────────

    [Fact]
    public async Task 批量创建_引用校验按组合去重_整组账单带同一个原因()
    {
        var counter = new CommandCounter();
        await using var context = CreateContext(counter);
        var missingCategory = Guid.NewGuid();
        var bills = Enumerable.Range(0, 50).Select(i => NewBill(categoryId: missingCategory, minute: i)).ToList();

        var result = await CreateService(context).CreateBillsAsync(bills);

        Assert.Equal(0, result.SuccessCount);
        Assert.Equal(50, result.Failures.Count);
        Assert.All(result.Failures, failure =>
        {
            // 与逐条创建时抛出的提示一致（见 BillSaveRegressionTests）
            var error = Assert.IsType<ArgumentException>(failure.Error);
            Assert.Contains("分类不存在", error.Message);
        });
        Assert.Equal(Enumerable.Range(0, 50), result.Failures.Select(f => f.Index));
        Assert.Equal(0, await CountBillsAsync());
        Assert.Empty(context.ChangeTracker.Entries<Bill>());

        // 50 条账单共用一次校验（用户存在 → 分类不存在，两条查询），而不是每条各查一遍
        Assert.True(counter.Count <= 4, $"50 条账单的引用校验用了 {counter.Count} 条数据库命令，应当按组合去重");
    }

    [Fact]
    public async Task 批量创建_引用没过的账单不影响其它账单_失败位置与输入对齐()
    {
        var missingCategory = Guid.NewGuid();
        var bills = new List<Bill>
        {
            NewBill(amount: 1m),
            NewBill(amount: 2m, categoryId: missingCategory),
            NewBill(amount: 3m),
            NewBill(amount: 4m, categoryId: missingCategory),
            NewBill(amount: 5m)
        };

        var result = await CreateService(_db.Context).CreateBillsAsync(bills);

        Assert.Equal(3, result.SuccessCount);
        Assert.Equal([1, 3], result.Failures.Select(f => f.Index));
        Assert.Equal(
            [1m, 3m, 5m],
            await _db.Context.Bills.IgnoreQueryFilters().OrderBy(b => b.Amount).Select(b => b.Amount).ToListAsync());
    }

    // ───────────────────────── 部分成功：数据库拒绝个别账单 ─────────────────────────

    [Fact]
    public async Task 批量创建_数据库拒绝其中几条_只有它们失败_其余照常入库()
    {
        await using var context = CreateContext(new PoisonRowInterceptor());
        var service = CreateService(context);
        var bills = NewBills(BillService.BatchSize * 2 + 50);

        // 两条坏账单分处不同的批：第一批、第二批各用二分查找定位一次，第三批整批保存
        const int firstPoisonIndex = 123;
        const int secondPoisonIndex = 300;
        bills[firstPoisonIndex].Amount = PoisonAmount;
        bills[secondPoisonIndex].Amount = PoisonAmount;

        var result = await service.CreateBillsAsync(bills);

        Assert.Equal(bills.Count - 2, result.SuccessCount);
        Assert.Equal([firstPoisonIndex, secondPoisonIndex], result.Failures.Select(f => f.Index));
        Assert.All(result.Failures, failure => Assert.IsType<DbUpdateException>(failure.Error));

        Assert.Equal(bills.Count - 2, await CountBillsAsync());
        Assert.False(await _db.Context.Bills.IgnoreQueryFilters().AnyAsync(b => b.Amount == PoisonAmount));
    }

    [Fact]
    public async Task 批量创建_有账单被拒绝之后_上下文干净_后面的保存不被连带失败()
    {
        await using var context = CreateContext(new PoisonRowInterceptor());
        var service = CreateService(context);
        var bills = NewBills(30);
        bills[7].Amount = PoisonAmount;

        var result = await service.CreateBillsAsync(bills);
        Assert.Single(result.Failures);

        // 失败的账单没有残留在变更跟踪器里——否则之后每一次（哪怕合法的）保存都会带着它再失败一次
        Assert.Empty(context.ChangeTracker.Entries<Bill>());

        var saved = await service.CreateBillAsync(NewBill(amount: 77m));
        Assert.NotEqual(Guid.Empty, saved.Id);
        Assert.Equal(30, await CountBillsAsync());
    }

    // ───────────────────────── 整批失败后：二分查找坏账单 ─────────────────────────
    //
    // 线上实测（PostgreSQL，每次保存都是一次网络往返）：1403 条里混 1 条坏账单，3 秒 → 15 秒——
    // 整批失败后逐条重试，那一批的 200 条要各保存一次（200 次往返）。改成对半拆开、逐步定位，
    // 保存次数从 O(批大小) 降到 O(坏账单数 × log₂批大小)。

    [Fact]
    public async Task 批量创建_一批里只有一条坏账单_二分定位_保存次数是对数级_不是逐条()
    {
        var poison = new PoisonRowInterceptor();
        await using var context = CreateContext(poison);
        var logger = new ListLogger<BillService>();
        var service = new BillService(context, logger);
        var bills = NewBills(BillService.BatchSize);
        const int poisonIndex = 137;
        bills[poisonIndex].Amount = PoisonAmount;

        var result = await service.CreateBillsAsync(bills);

        Assert.Equal(bills.Count - 1, result.SuccessCount);
        Assert.Equal([poisonIndex], result.Failures.Select(f => f.Index));
        Assert.Equal(bills.Count - 1, await CountBillsAsync());

        // 逐条重试要 201 次保存（1 次整批 + 200 次逐条）；二分每拆一层最多试两半，共 1 + 2 × ⌈log₂200⌉ = 17 次
        var maxAttempts = 1 + 2 * (int)Math.Ceiling(Math.Log2(BillService.BatchSize));
        _output.WriteLine(
            $"{BillService.BatchSize} 条里 1 条坏账单：保存 {poison.SaveAttempts} 次（二分上限 {maxAttempts}；逐条重试是 {BillService.BatchSize + 1} 次）");
        Assert.InRange(poison.SaveAttempts, 2, maxAttempts);

        // 日志不被逐层的中间失败刷屏：整批失败记 1 条警告，真正出问题的那条账单记 1 条错误
        Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.Single(logger.Entries, e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task 批量创建_坏账单散落在各种位置_相邻的_首尾的_跨批的_恰好是它们失败()
    {
        var poison = new PoisonRowInterceptor();
        await using var context = CreateContext(poison);
        var bills = NewBills(BillService.BatchSize * 2 + 50); // 450 条：200 / 200 / 50 三批

        // 0、1：首批开头相邻的两条；99、100：首批对半拆开的分界线两侧；199 / 200：首批最后一条与第二批第一条；449：最后一条
        int[] poisonIndexes = [0, 1, 99, 100, 199, 200, 449];
        foreach (var index in poisonIndexes)
        {
            bills[index].Amount = PoisonAmount;
        }

        var result = await CreateService(context).CreateBillsAsync(bills);

        Assert.Equal(bills.Count - poisonIndexes.Length, result.SuccessCount);
        Assert.Equal(poisonIndexes, result.Failures.Select(f => f.Index));
        Assert.All(result.Failures, failure => Assert.IsType<DbUpdateException>(failure.Error));
        Assert.Empty(context.ChangeTracker.Entries<Bill>());

        // 入库的正好是没被拒绝的那些：每条账单的交易时间（NewBills 里按下标错开分钟）各不相同，可以逐条对上
        var expectedTicks = Enumerable.Range(0, bills.Count)
            .Except(poisonIndexes)
            .Select(i => new DateTime(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc).AddMinutes(i).Ticks)
            .Order()
            .ToList();
        var savedTicks = (await _db.Context.Bills.AsNoTracking().IgnoreQueryFilters().Select(b => b.TransactionTime).ToListAsync())
            .Select(time => time.Ticks)
            .Order()
            .ToList();
        Assert.Equal(expectedTicks, savedTicks);
    }

    [Fact]
    public async Task 批量创建_二分边界_各种批大小下坏账单在任意位置_都恰好只有它失败()
    {
        await using var context = CreateContext(new PoisonRowInterceptor());
        var service = CreateService(context);
        var mismatches = new List<string>();

        // 奇数 / 偶数 / 2 的幂 / 刚好比 2 的幂多一条：拆分点的取整最容易在这些大小上差一条
        foreach (var size in new[] { 1, 2, 3, 4, 5, 7, 8, 9, 16, 17 })
        {
            for (var poisonIndex = 0; poisonIndex < size; poisonIndex++)
            {
                await _db.Context.Bills.IgnoreQueryFilters().ExecuteDeleteAsync();

                var bills = NewBills(size);
                bills[poisonIndex].Amount = PoisonAmount;

                var result = await service.CreateBillsAsync(bills);
                var saved = await CountBillsAsync();

                if (!result.Failures.Select(f => f.Index).SequenceEqual([poisonIndex])
                    || result.SuccessCount != size - 1
                    || saved != size - 1)
                {
                    mismatches.Add(
                        $"批大小 {size}、坏账单在第 {poisonIndex} 条：失败下标 [{string.Join(",", result.Failures.Select(f => f.Index))}]，" +
                        $"成功 {result.SuccessCount}，入库 {saved}");
                }
            }
        }

        Assert.Empty(mismatches);
    }

    [Fact]
    public async Task 批量创建_整批都被拒绝_逐条失败_保存次数是二叉树的节点数()
    {
        var poison = new PoisonRowInterceptor();
        await using var context = CreateContext(poison);
        var bills = NewBills(7);
        foreach (var bill in bills)
        {
            bill.Amount = PoisonAmount;
        }

        var result = await CreateService(context).CreateBillsAsync(bills);

        Assert.Equal(0, result.SuccessCount);
        Assert.Equal(Enumerable.Range(0, bills.Count), result.Failures.Select(f => f.Index));
        Assert.Equal(0, await CountBillsAsync());
        Assert.Empty(context.ChangeTracker.Entries<Bill>());

        // 极端情形的代价：每一层拆开的两半都失败，7 个叶子的二叉树共 2 × 7 − 1 = 13 个节点、每个保存一次（逐条重试是 1 + 7 = 8 次）。
        // 守住它，是为了日后改拆分策略时不会悄悄把极端情形的代价推高
        Assert.Equal(2 * bills.Count - 1, poison.SaveAttempts);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task 批量创建_偶发的整批失败_账单本身没问题_重试后全部入库_不会被误判成坏账单(int failFirst)
    {
        // 死锁 / 连接闪断这类失败，重试就好了。不能靠「左半边成功，右半边就一定有坏账单」这种排除法下结论——
        // 否则偶发失败会把没毛病的账单误记成失败（甚至漏存）
        await using var context = CreateContext(new FlakyInterceptor(failFirst));
        var bills = NewBills(BillService.BatchSize);

        var result = await CreateService(context).CreateBillsAsync(bills);

        Assert.Equal(bills.Count, result.SuccessCount);
        Assert.Empty(result.Failures);
        Assert.Equal(bills.Count, await CountBillsAsync());
        Assert.Equal(bills.Count, await _db.Context.Bills.IgnoreQueryFilters().Select(b => b.Id).Distinct().CountAsync());
        Assert.Empty(context.ChangeTracker.Entries<Bill>());
    }

    // ───────────────────────── 导入接口 ─────────────────────────

    private ImportController CreateController(ApplicationDbContext context, IEnumerable<ImportedBill> importedBills)
    {
        var parser = new StubCsvParser();
        parser.Bills.AddRange(importedBills);

        return new ImportController(
            parser,
            CreateService(context),
            new CategoryService(context, NullLogger<CategoryService>.Instance),
            new PaymentChannelService(context, NullLogger<PaymentChannelService>.Instance),
            new LedgerMemberService(context))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        new[] { new Claim(ClaimTypes.NameIdentifier, _db.User.Id.ToString()) },
                        "test"))
                }
            }
        };
    }

    private static ImportedBill NewImportedBill(decimal amount, bool isIncome = false, int minute = 0) => new()
    {
        TransactionTime = new DateTime(2026, 3, 1, 8, 30, 0).AddMinutes(minute),
        Amount = amount,
        IsIncome = isIncome,
        Description = isIncome ? "测试收入" : "测试商户",
        MerchantName = isIncome ? "测试收入" : "测试商户"
    };

    /// <summary>导入接口的正常响应体 <c>{ totalCount, successCount, failCount, errors }</c></summary>
    private static JsonElement BodyOf(IActionResult result) =>
        JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value);

    private static List<string> ErrorsOf(JsonElement body) =>
        body.GetProperty("errors").EnumerateArray().Select(e => e.GetString()!).ToList();

    [Fact]
    public async Task 导入_上千条账单一次入库_统计账本来源与交易时间都对()
    {
        var count = BillService.BatchSize * 2 + 57;
        var importedBills = Enumerable.Range(0, count)
            .Select(i => NewImportedBill(amount: 1m + i, isIncome: i % 5 == 0, minute: i))
            .ToList();

        var result = await CreateController(_db.Context, importedBills).ImportAlipayBill(new ImportRequest
        {
            CsvContent = "x",
            LedgerId = _ledger.Id,
            UtcOffsetMinutes = 480
        });

        var body = BodyOf(result);
        Assert.Equal(count, body.GetProperty("totalCount").GetInt32());
        Assert.Equal(count, body.GetProperty("successCount").GetInt32());
        Assert.Equal(0, body.GetProperty("failCount").GetInt32());
        Assert.Empty(ErrorsOf(body));

        var saved = await _db.Context.Bills.AsNoTracking().IgnoreQueryFilters().ToListAsync();
        Assert.Equal(count, saved.Count);
        Assert.All(saved, bill =>
        {
            Assert.Equal(_ledger.Id, bill.LedgerId);
            Assert.Equal(BillSource.Import, bill.Source);
            Assert.Equal(SyncStatus.Pending, bill.SyncStatus);
        });
        Assert.Equal(count / 5 + 1, saved.Count(b => b.Type == BillType.Income));

        // 东八区 2026-03-01 08:30 = UTC 00:30（时间换算与改造前一致，见 ImportTimeZoneTests）
        var first = saved.Single(b => b.Amount == 1m);
        Assert.Equal(new DateTime(2026, 3, 1, 0, 30, 0).Ticks, first.TransactionTime.Ticks);
    }

    [Fact]
    public async Task 导入_转换失败的行与入库失败的行一起按行号排序返回()
    {
        // 预设的「其他收入」被删：收入行匹配不到分类，在转换成账单这一步就失败（支出行不受影响）
        var otherIncome = await _db.Context.Categories.FirstAsync(c => c.IsPreset && c.Name == "其他收入");
        otherIncome.IsDeleted = true;
        await _db.Context.SaveChangesAsync();

        await using var context = CreateContext(new PoisonRowInterceptor());
        var importedBills = new List<ImportedBill>
        {
            NewImportedBill(10m),                       // 第 1 条：成功
            NewImportedBill(20m, isIncome: true),       // 第 2 条：转换失败
            NewImportedBill(30m),                       // 第 3 条：成功
            NewImportedBill(40m, isIncome: true),       // 第 4 条：转换失败
            NewImportedBill(PoisonAmount),              // 第 5 条：被数据库拒绝
            NewImportedBill(60m)                        // 第 6 条：成功
        };

        var result = await CreateController(context, importedBills).ImportAlipayBill(new ImportRequest
        {
            CsvContent = "x",
            LedgerId = _ledger.Id,
            UtcOffsetMinutes = 480
        });

        var body = BodyOf(result);
        Assert.Equal(6, body.GetProperty("totalCount").GetInt32());
        Assert.Equal(3, body.GetProperty("successCount").GetInt32());
        Assert.Equal(3, body.GetProperty("failCount").GetInt32());

        // 两个阶段的失败合在一起，按行号从小到大；行号是 CSV 里的第几条（从 1 起），不是批量里的下标
        var errors = ErrorsOf(body);
        Assert.Equal(3, errors.Count);
        Assert.StartsWith("第 2 条: ", errors[0]);
        Assert.StartsWith("第 4 条: ", errors[1]);
        Assert.Equal($"第 5 条: {PoisonRowInterceptor.Message}", errors[2]);

        Assert.Equal(
            [10m, 30m, 60m],
            await _db.Context.Bills.IgnoreQueryFilters().OrderBy(b => b.Amount).Select(b => b.Amount).ToListAsync());
    }

    [Fact]
    public async Task 导入_错误最多返回前10条_失败总数照实统计()
    {
        var otherIncome = await _db.Context.Categories.FirstAsync(c => c.IsPreset && c.Name == "其他收入");
        otherIncome.IsDeleted = true;
        await _db.Context.SaveChangesAsync();

        var importedBills = Enumerable.Range(0, 15)
            .Select(i => NewImportedBill(1m + i, isIncome: true, minute: i))
            .ToList();

        var result = await CreateController(_db.Context, importedBills).ImportAlipayBill(new ImportRequest
        {
            CsvContent = "x",
            LedgerId = _ledger.Id
        });

        var body = BodyOf(result);
        Assert.Equal(15, body.GetProperty("failCount").GetInt32());
        Assert.Equal(0, body.GetProperty("successCount").GetInt32());

        var errors = ErrorsOf(body);
        Assert.Equal(10, errors.Count);
        Assert.StartsWith("第 1 条: ", errors[0]);
        Assert.StartsWith("第 10 条: ", errors[9]);
        Assert.Equal(0, await CountBillsAsync());
    }
}
