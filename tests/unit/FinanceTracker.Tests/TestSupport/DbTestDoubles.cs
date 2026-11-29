using System.Data.Common;
using FinanceTracker.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace FinanceTracker.Tests.TestSupport;

// 批量写入类测试（导入、云端同步推送）共用的数据库测试替身：
// 云端数据库每次往返都有网络延迟，上千条账单的耗时几乎全部取决于「往返了多少次」，
// 所以这些用例不计时（计时在 CI 上不稳），而是数命令、数保存次数，并模拟数据库拒绝个别账单 / 偶发失败。

/// <summary>数数据库命令：每条命令就是一次与数据库的往返</summary>
internal sealed class CommandCounter : DbCommandInterceptor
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
/// 模拟「数据库拒绝某几条账单」（外键 / 约束 / 超长之类）：保存时只要待保存的账单（新增或修改）里有金额等于
/// <see cref="PoisonAmount"/> 的，就抛 <see cref="DbUpdateException"/>——抛出的位置与真实的数据库失败一样，在保存过程之内
/// </summary>
internal sealed class PoisonRowInterceptor : SaveChangesInterceptor
{
    /// <summary>被模拟的数据库拒绝入库的金额：金额等于它的账单，保存时一定失败</summary>
    public const decimal PoisonAmount = 999.99m;

    public const string Message = "模拟：数据库拒绝了这条账单";

    private int _saveAttempts;

    /// <summary>保存被调用的次数（成功的和被拒绝的都算）。真实的云端数据库里每次保存至少是一次往返，所以它就是耗时的量纲</summary>
    public int SaveAttempts => _saveAttempts;

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _saveAttempts);

        var poisoned = eventData.Context!.ChangeTracker.Entries<Bill>()
            .Any(entry => (entry.State == EntityState.Added || entry.State == EntityState.Modified)
                          && entry.Entity.Amount == PoisonAmount);

        if (poisoned)
        {
            throw new DbUpdateException(Message);
        }

        return new ValueTask<InterceptionResult<int>>(result);
    }
}

/// <summary>
/// 模拟「数据库拒绝补建某个分类 / 支付渠道 / 账本」（PostgreSQL 里名称超过 50 个字符会被拒，SQLite 不限长度，只能模拟）：
/// 保存时只要新增的分类 / 支付渠道 / 账本里有名称等于 <see cref="PoisonName"/> 的，就抛 <see cref="DbUpdateException"/>
/// </summary>
internal sealed class PoisonReferenceInterceptor : SaveChangesInterceptor
{
    /// <summary>名称等于它的新增分类 / 支付渠道 / 账本，保存时一定失败</summary>
    public const string PoisonName = "毒引用";

    public const string Message = "模拟：数据库拒绝了这个引用";

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        var poisoned = eventData.Context!.ChangeTracker.Entries()
            .Where(entry => entry.State == EntityState.Added)
            .Any(entry => entry.Entity switch
            {
                Category category => category.Name == PoisonName,
                PaymentChannel channel => channel.Name == PoisonName,
                Ledger ledger => ledger.Name == PoisonName,
                _ => false
            });

        if (poisoned)
        {
            throw new DbUpdateException(Message);
        }

        return new ValueTask<InterceptionResult<int>>(result);
    }
}

/// <summary>
/// 模拟「请求在保存的过程中被放弃」（客户端超时 / 断开，请求令牌被取消）。取消发生的方式由 <see cref="CancelMode"/> 决定。
/// </summary>
internal sealed class CancelInterceptor : SaveChangesInterceptor
{
    public enum CancelMode
    {
        /// <summary>第一次保存正常提交，提交之后令牌被取消（之后的批次不应再开始）</summary>
        AfterFirstSave,

        /// <summary>第一次保存时令牌被取消，并抛出 <see cref="OperationCanceledException"/>（驱动正常的取消表现）</summary>
        ThrowCancellation,

        /// <summary>第一次保存时令牌被取消，驱动却把取消包进了 <see cref="DbUpdateException"/>（取消发生在数据库调用中途时可能出现）</summary>
        ThrowWrappedCancellation
    }

    private readonly CancellationTokenSource _cancellation;
    private readonly CancelMode _mode;
    private int _saveAttempts;

    public CancelInterceptor(CancellationTokenSource cancellation, CancelMode mode)
    {
        _cancellation = cancellation;
        _mode = mode;
    }

    /// <summary>保存被调用的次数</summary>
    public int SaveAttempts => _saveAttempts;

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _saveAttempts);

        switch (_mode)
        {
            case CancelMode.ThrowCancellation:
                _cancellation.Cancel();
                throw new OperationCanceledException(_cancellation.Token);
            case CancelMode.ThrowWrappedCancellation:
                _cancellation.Cancel();
                throw new DbUpdateException("模拟：取消时被驱动包成了别的异常", new OperationCanceledException(_cancellation.Token));
        }

        return new ValueTask<InterceptionResult<int>>(result);
    }

    public override ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        if (_mode == CancelMode.AfterFirstSave && _saveAttempts == 1)
        {
            _cancellation.Cancel();
        }

        return new ValueTask<int>(result);
    }
}

/// <summary>
/// 模拟「偶发的整批失败」（死锁 / 连接闪断之类——账单本身没问题）：前 <c>failFirst</c> 次保存无条件失败，之后一切正常。
/// 用来确认重试逻辑不会靠「排除法」把没毛病的账单误判成坏账单
/// </summary>
internal sealed class FlakyInterceptor : SaveChangesInterceptor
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
