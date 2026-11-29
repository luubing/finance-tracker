using System.Diagnostics;
using FinanceTracker.Core.Entities;
using FinanceTracker.Core.Enums;
using FinanceTracker.Core.Exceptions;
using FinanceTracker.Core.Interfaces;
using FinanceTracker.Core.Models;
using Microsoft.EntityFrameworkCore;

namespace FinanceTracker.Api.Services;

/// <summary>
/// 云端同步推送的批量处理：客户端一次把待同步账单推上来（单次同步最多一千条），服务端对每条账单做「后写入优先」裁决并落库。
///
/// 为什么不能逐条处理：每条账单要与数据库往返 6 次以上（账本 / 分类 / 支付渠道的存在性校验各 1 次、账本写权限校验 1 次、
/// 查云端旧版本 1 次、保存 1 次）。云端数据库每次往返有网络延迟（线上约 60 毫秒），实测每条账单 361 毫秒，
/// 556 条要 200 秒，而客户端的请求 100 秒就超时放弃——服务端其实处理完了，手机却收不到回执，账单一直停在「待同步」，
/// 下次再推同样超时，永远同步不上。
///
/// 现在的做法（语义与逐条处理完全一致，只是往返次数不再随账单条数成倍增长）：
/// <list type="number">
/// <item>账本 / 分类 / 支付渠道的存在性、缺失时的补建，以及账本的写权限，都按「不同的」账本 / 分类 / 渠道去重，各校验一次；</item>
/// <item>账单按批（<see cref="BatchSize"/> 条）处理：一次查出这一批在云端的旧版本，在内存里逐条裁决，一次保存；</item>
/// <item>
/// 一批保存失败时，把这一段账单对半拆开、各自从头再走一遍（重新查旧版本、重新裁决、重新保存），逐步定位出问题的账单（二分查找）：
/// 好账单照常入库，坏账单各自带着原因失败——不让一条脏数据拖累整批，也不会因为偶发失败把没毛病的账单误判成失败；
/// </item>
/// <item>
/// 同一个 Id 在一次请求里出现多次时（客户端不会这么发，但要有确定的语义），后出现的放到后面的轮次：
/// 前一轮保存之后，后一轮读到的就是前一轮写入的云端版本，与逐条处理时的先后裁决完全一致。
/// </item>
/// </list>
///
/// 不变的规则：归属以 JWT 里的用户为准（<see cref="BillSyncDto.ToEntity"/> 不信任 DTO 的 UserId）；缺失的分类 / 支付渠道只补建为推送者的私有数据、
/// 不信任 DTO 的「我是预设」标记（<c>allowCreatePreset=false</c>，见 ADR 0006）；云端账单可能处于软删除状态，查旧版本要 IgnoreQueryFilters；
/// 单条账单失败只影响那一条。保存沿用 <c>ApplicationDbContext.SaveChangesAsync</c>——服务端写库照常盖 UpdatedAt（这里不在同步时间戳作用域内）。
///
/// 日志：EF 对每次失败的保存各记一条 Error，其中 <c>Microsoft.EntityFrameworkCore.Database.Command</c> 那条带着整批 INSERT 的完整 SQL
/// （200 条语句 400 多行），而二分定位一个坏账单要失败约 9 次保存——线上实测前 4 次失败的保存就打了 982 行，撞上 journald 的
/// 1000 行 / 30 秒默认限流，后面的日志（包括这里自己记的）全被吞掉。所以 <c>appsettings.json</c> 里把这个类别关了
/// （带异常的 <c>Microsoft.EntityFrameworkCore.Update</c> 保留，其它推送接口失败时没有自己的日志，它是唯一的服务端痕迹）；
/// 失败的原因由这里负责：每次推送最多逐条详细记 <see cref="MaxDetailedFailureLogs"/> 条，其余汇总成一条警告，每条失败的原因仍完整地随响应回给手机。
/// </summary>
public sealed class BillPushProcessor
{
    /// <summary>
    /// 每批提交的账单条数。一批最多 200 个 INSERT / UPDATE：PostgreSQL 驱动会把它们合并成一次往返，
    /// 又不至于让一批失败后二分定位的层数太多（⌈log₂200⌉ = 8）。
    /// </summary>
    public const int BatchSize = 200;

    /// <summary>
    /// 每次推送最多逐条详细记几条失败（账单保存失败、引用补建失败）。
    /// 整批都有毛病的系统性问题（比如每条备注都超长）不能让日志自己刷屏，超出的只计数、汇总成一条警告；
    /// 每条失败的原因仍然完整地随响应回给手机。「引用 / 写权限校验被拒」的警告按原因分组，种类数也不超过这个上限（不占上面的额度）。
    /// </summary>
    public const int MaxDetailedFailureLogs = 5;

    private const string Pushed = "pushed";
    private const string Pulled = "pulled";
    private const string Failed = "failed";

    private readonly IApplicationDbContext _context;
    private readonly ILedgerMemberService _ledgerMemberService;
    private readonly ILogger _logger;

    public BillPushProcessor(IApplicationDbContext context, ILedgerMemberService ledgerMemberService, ILogger logger)
    {
        _context = context;
        _ledgerMemberService = ledgerMemberService;
        _logger = logger;
    }

    /// <summary>
    /// 处理一次推送：返回的结果与 <paramref name="bills"/> 一一对应、顺序一致。
    /// </summary>
    /// <param name="userId">推送者（取自 JWT）；账单一律归属他</param>
    /// <param name="bills">待推送的账单</param>
    /// <param name="cancellationToken">请求被放弃（客户端超时 / 断开）时取消：不再继续处理剩下的账单，已保存的批次保持保存（重推是幂等的）</param>
    public async Task<SyncPushResponse> ProcessAsync(
        Guid userId, IReadOnlyList<BillSyncDto> bills, CancellationToken cancellationToken = default)
    {
        var dtos = bills.Where(bill => bill != null).ToList();
        if (dtos.Count == 0)
        {
            return new SyncPushResponse();
        }

        var stopwatch = Stopwatch.StartNew();
        var state = new PushState(userId, dtos);

        // 1. 引用与写权限：按不同的账本 / 分类 / 渠道去重，各校验一次
        var references = await ValidateReferencesAsync(userId, dtos, state, cancellationToken);
        var rejections = new List<Exception>();
        for (var index = 0; index < dtos.Count; index++)
        {
            var rejection = references.FailureOf(dtos[index]);
            if (rejection != null)
            {
                state.Fail(index, rejection);
                rejections.Add(rejection);
            }
        }

        // 同一个原因（同一个账本没有写权限、同一个分类补建失败……）只记一条日志，不按账单条数刷屏；原因的种类也设上限
        // （这里不占逐条失败的额度：汇总警告数的是「没逐条记录的失败」，不是被挡下的日志条数）
        foreach (var group in rejections.GroupBy(rejection => rejection).Take(MaxDetailedFailureLogs))
        {
            _logger.LogWarning(group.Key, "云端同步推送：{Count} 条账单因引用或写权限校验未通过而被拒绝，用户: {UserId}", group.Count(), userId);
        }

        // 2. 余下的账单按「轮」排好（Id 不重复的请求只有一轮），每一轮按批提交
        foreach (var round in SplitIntoRounds(dtos, state.Results))
        {
            for (var start = 0; start < round.Count; start += BatchSize)
            {
                state.Chunks++;
                await ProcessRangeAsync(state, round, start, Math.Min(BatchSize, round.Count - start), isChunkRoot: true, cancellationToken);
            }
        }

        var results = state.Results
            .Select(result => result ?? throw new InvalidOperationException("推送结果缺失：有账单既没有成功也没有失败"))
            .ToList();
        var failed = results.Count(result => result.Action == Failed);

        if (state.LogBudget.Suppressed > 0)
        {
            _logger.LogWarning(
                "云端同步推送：另有 {Count} 条失败没有逐条记录（每次推送最多逐条记 {Limit} 条），用户: {UserId}",
                state.LogBudget.Suppressed, MaxDetailedFailureLogs, userId);
        }

        _logger.LogInformation(
            "云端同步推送：共 {Total} 条，新建 {Created} 条，覆盖 {Overwritten} 条，采用云端版本 {Pulled} 条，失败 {Failed} 条，分 {Chunks} 批提交，耗时 {ElapsedMs} 毫秒",
            dtos.Count, state.Created, state.Overwritten, state.Pulled, failed, state.Chunks, stopwatch.ElapsedMilliseconds);

        return new SyncPushResponse
        {
            Results = results,
            SyncedCount = results.Count - failed,
            FailedCount = failed
        };
    }

    // ───────────────────────── 引用与写权限 ─────────────────────────

    /// <summary>
    /// 校验并补建账单引用的账本 / 分类 / 支付渠道，再校验账本的写权限——都按不同的 Id 去重，每个 Id 只校验一次。
    /// 补建必须在写权限校验之前：账本在云端尚不存在时（如账本推送曾失败），校验会因「账本不存在」抛异常，
    /// 导致该账本的账单永远无法推送；补建只会以推送者身份创建全新账本（已存在的不会被创建），不存在越权风险。
    /// </summary>
    private async Task<ReferenceFailures> ValidateReferencesAsync(
        Guid userId, IReadOnlyList<BillSyncDto> dtos, PushState state, CancellationToken cancellationToken)
    {
        var failures = new ReferenceFailures();

        // 每个 Id 取最先引用它的那条账单：缺失时按它携带的名称 / 图标补建（逐条处理时也是最先遇到它的账单去补建）
        var ledgers = FirstReferencing(dtos, dto => ReferencedLedgerId(dto));
        var categories = FirstReferencing(dtos, dto => dto.CategoryId);
        var channels = FirstReferencing(dtos, dto => dto.PaymentChannelId);

        // IgnoreQueryFilters：只要行存在（含软删除）即满足外键，避免重复 Add 相同主键
        if (ledgers.Count > 0)
        {
            var ids = ledgers.Keys.ToList();
            var existing = (await _context.Ledgers.IgnoreQueryFilters()
                .Where(ledger => ids.Contains(ledger.Id)).Select(ledger => ledger.Id)
                .ToListAsync(cancellationToken)).ToHashSet();
            var missing = ledgers.Where(pair => !existing.Contains(pair.Key))
                .Select(pair => pair.Value.ToMissingLedger(userId)).ToList();
            await SaveNewEntitiesAsync(missing, ledger => _context.Ledgers.Add(ledger), ledger => ledger.Id, failures.Ledgers, state, cancellationToken);
        }

        // 服务端处理客户端推送时不信任 DTO 的「我是预设」标记：缺失的分类 / 支付渠道一律补建为推送者的私有数据（allowCreatePreset: false）
        {
            var ids = categories.Keys.ToList();
            var existing = (await _context.Categories.IgnoreQueryFilters()
                .Where(category => ids.Contains(category.Id)).Select(category => category.Id)
                .ToListAsync(cancellationToken)).ToHashSet();
            var missing = categories.Where(pair => !existing.Contains(pair.Key))
                .Select(pair => pair.Value.ToMissingCategory(userId, allowCreatePreset: false)).ToList();
            await SaveNewEntitiesAsync(missing, category => _context.Categories.Add(category), category => category.Id, failures.Categories, state, cancellationToken);
        }

        {
            var ids = channels.Keys.ToList();
            var existing = (await _context.PaymentChannels.IgnoreQueryFilters()
                .Where(channel => ids.Contains(channel.Id)).Select(channel => channel.Id)
                .ToListAsync(cancellationToken)).ToHashSet();
            var missing = channels.Where(pair => !existing.Contains(pair.Key))
                .Select(pair => pair.Value.ToMissingPaymentChannel(userId, allowCreatePreset: false)).ToList();
            await SaveNewEntitiesAsync(missing, channel => _context.PaymentChannels.Add(channel), channel => channel.Id, failures.Channels, state, cancellationToken);
        }

        // 共享账本写权限：Viewer / 非成员不能把账单归属到共享账本；账本不存在（含已软删除）也在这里被拦下
        foreach (var ledgerId in ledgers.Keys)
        {
            if (failures.Ledgers.ContainsKey(ledgerId))
            {
                continue;
            }

            try
            {
                await _ledgerMemberService.EnsureCanWriteAsync(ledgerId, userId);
            }
            catch (Exception ex) when (IsFailureOfEntities(ex, cancellationToken))
            {
                failures.LedgerWrite[ledgerId] = ex;
            }
        }

        return failures;
    }

    /// <summary>
    /// 把新补建的引用实体保存下来；保存失败（如名称超长被数据库拒绝）时对半拆开、定位出补建不了的那个，
    /// 只让引用它的账单失败，其它引用与账单不受影响。
    /// </summary>
    private async Task SaveNewEntitiesAsync<T>(
        IReadOnlyList<T> entities, Action<T> add, Func<T, Guid> idOf, Dictionary<Guid, Exception> failures,
        PushState state, CancellationToken cancellationToken) where T : class
    {
        if (entities.Count > 0)
        {
            await SaveNewEntityRangeAsync(entities, 0, entities.Count, add, idOf, failures, state, cancellationToken);
        }
    }

    private async Task SaveNewEntityRangeAsync<T>(
        IReadOnlyList<T> entities, int start, int count, Action<T> add, Func<T, Guid> idOf,
        Dictionary<Guid, Exception> failures, PushState state, CancellationToken cancellationToken) where T : class
    {
        cancellationToken.ThrowIfCancellationRequested();

        var range = entities.Skip(start).Take(count).ToList();
        try
        {
            foreach (var entity in range)
            {
                add(entity);
            }

            await _context.SaveChangesAsync(cancellationToken);
            Detach(range);
            return;
        }
        catch (Exception ex) when (IsFailureOfEntities(ex, cancellationToken))
        {
            Detach(range);
            if (count == 1)
            {
                var id = idOf(range[0]);
                if (state.LogBudget.TryTake())
                {
                    _logger.LogWarning(ex, "云端同步推送：补建 {EntityType} {EntityId} 失败", typeof(T).Name, id);
                }

                failures[id] = ex;
                return;
            }
        }

        var half = count / 2;
        await SaveNewEntityRangeAsync(entities, start, half, add, idOf, failures, state, cancellationToken);
        await SaveNewEntityRangeAsync(entities, start + half, count - half, add, idOf, failures, state, cancellationToken);
    }

    // ───────────────────────── 账单：分轮、分批、裁决、保存 ─────────────────────────

    /// <summary>
    /// 把还没有结果的账单（没被引用 / 权限校验挡下的）按「轮」排好：同一个 Id 第 N 次出现的放进第 N 轮，
    /// 所以每一轮内的 Id 互不相同。常见情形（Id 不重复）只有一轮。
    /// </summary>
    private static List<List<int>> SplitIntoRounds(IReadOnlyList<BillSyncDto> dtos, CloudSyncPushItemResult?[] results)
    {
        var rounds = new List<List<int>>();
        var occurrences = new Dictionary<Guid, int>();
        for (var index = 0; index < dtos.Count; index++)
        {
            if (results[index] != null)
            {
                continue;
            }

            var id = dtos[index].Id;
            var round = occurrences.GetValueOrDefault(id);
            occurrences[id] = round + 1;
            if (round == rounds.Count)
            {
                rounds.Add(new List<int>());
            }

            rounds[round].Add(index);
        }

        return rounds;
    }

    /// <summary>
    /// 处理 <paramref name="indexes"/> 里 [start, start + count) 这一段账单：查旧版本 → 逐条裁决 → 一次保存。
    /// 保存失败就把这一段对半拆开，各自从头再来（重新查旧版本、重新裁决），直到定位到单条失败的账单。
    /// 从头再来是刻意的：失败之后变更跟踪器里的实体状态已被丢弃，拿着它们继续判断不可靠；重新读一遍数据库才是确定的。
    /// </summary>
    private async Task ProcessRangeAsync(
        PushState state, IReadOnlyList<int> indexes, int start, int count, bool isChunkRoot, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var range = new List<int>(count);
        for (var position = start; position < start + count; position++)
        {
            range.Add(indexes[position]);
        }

        var tracked = new List<object>();
        try
        {
            // IgnoreQueryFilters：云端账单可能处于软删除状态（IsDeleted=true），
            // 若被全局过滤器过滤掉会被误判为“新建”，导致主键冲突。
            // 只查推送者自己的账单：别人名下同 Id 的账单读不到，按"新建"处理，由数据库的主键约束拒绝
            var ids = range.Select(index => state.Bills[index].Id).ToList();
            var existing = await _context.Bills
                .IgnoreQueryFilters()
                .AsTracking()
                .Where(bill => bill.UserId == state.UserId && ids.Contains(bill.Id))
                .ToDictionaryAsync(bill => bill.Id, cancellationToken);
            tracked.AddRange(existing.Values);

            var decided = new List<(int Index, CloudSyncPushItemResult Result, Outcome Outcome)>(count);
            foreach (var index in range)
            {
                var dto = state.Bills[index];
                if (!existing.TryGetValue(dto.Id, out var cloud))
                {
                    // 本地有、云端没有 → 在云端创建（UserId 以服务端为准）
                    var created = dto.ToEntity(state.UserId);
                    created.SyncStatus = SyncStatus.Synced;
                    _context.Bills.Add(created);
                    tracked.Add(created);
                    decided.Add((index, new CloudSyncPushItemResult(dto.Id, Pushed, null), Outcome.Created));
                }
                else if (dto.UpdatedAt >= cloud.UpdatedAt)
                {
                    // 本地版本更新或相同 → 用本地数据覆盖云端（后写入优先）
                    dto.ApplyTo(cloud);
                    cloud.SyncStatus = SyncStatus.Synced;
                    decided.Add((index, new CloudSyncPushItemResult(dto.Id, Pushed, null), Outcome.Overwritten));
                }
                else
                {
                    // 云端版本更新 → 返回云端权威数据，客户端据此覆盖本地
                    decided.Add((index, new CloudSyncPushItemResult(dto.Id, Pulled, BillSyncDto.FromEntity(cloud)), Outcome.Pulled));
                }
            }

            await _context.SaveChangesAsync(cancellationToken);

            foreach (var (index, result, outcome) in decided)
            {
                state.Results[index] = result;
                state.Count(outcome);
            }

            // 保存之后摘掉：上千条账单每次保存都要遍历全部被跟踪的实体盖时间戳，不摘的话跟踪器越长越大、越存越慢
            Detach(tracked);
            return;
        }
        catch (Exception ex) when (IsFailureOfEntities(ex, cancellationToken))
        {
            Detach(tracked);

            if (count == 1)
            {
                var index = range[0];
                if (state.LogBudget.TryTake())
                {
                    _logger.LogError(ex, "云端同步推送：账单保存失败，用户: {UserId}, 账单: {BillId}", state.UserId, state.Bills[index].Id);
                }

                state.Fail(index, ex);
                return;
            }

            if (isChunkRoot)
            {
                _logger.LogWarning(ex, "云端同步推送：整批保存 {Count} 条账单失败，对半拆开逐步定位出问题的账单", count);
            }
        }

        var half = count / 2;
        await ProcessRangeAsync(state, indexes, start, half, isChunkRoot: false, cancellationToken);
        await ProcessRangeAsync(state, indexes, start + half, count - half, isChunkRoot: false, cancellationToken);
    }

    // ───────────────────────── 小工具 ─────────────────────────

    /// <summary>
    /// 这个异常是不是「这些实体自己的问题」（要记成失败、二分定位）。请求被放弃（取消）造成的异常不是：
    /// 取消要原样抛出去，不能记成账单失败、更不能再拆开重试——取消发生在数据库调用中途时，驱动可能把它包进别的异常类型，
    /// 所以除了异常类型，还要看令牌本身。
    /// </summary>
    private static bool IsFailureOfEntities(Exception ex, CancellationToken cancellationToken) =>
        ex is not OperationCanceledException && !cancellationToken.IsCancellationRequested;

    /// <summary>账单归属的账本 Id；没有账本（历史账单）或空 Guid 都不需要补建 / 校验账本</summary>
    private static Guid? ReferencedLedgerId(BillSyncDto dto) =>
        dto.LedgerId is { } id && id != Guid.Empty ? id : null;

    /// <summary>每个被引用的 Id → 最先引用它的那条账单</summary>
    private static Dictionary<Guid, BillSyncDto> FirstReferencing(IReadOnlyList<BillSyncDto> dtos, Func<BillSyncDto, Guid?> keyOf)
    {
        var first = new Dictionary<Guid, BillSyncDto>();
        foreach (var dto in dtos)
        {
            if (keyOf(dto) is { } key)
            {
                first.TryAdd(key, dto);
            }
        }

        return first;
    }

    /// <summary>
    /// 把实体从变更跟踪器里摘掉（保存成功后释放跟踪、保存失败后清掉残留）。
    /// IApplicationDbContext 不暴露 ChangeTracker，需向下转型到 DbContext。
    /// </summary>
    private void Detach(IEnumerable<object> entities)
    {
        if (_context is not DbContext dbContext)
        {
            return;
        }

        foreach (var entity in entities)
        {
            dbContext.Entry(entity).State = EntityState.Detached;
        }
    }

    private enum Outcome
    {
        Created,
        Overwritten,
        Pulled
    }

    /// <summary>一次推送的运行状态：每条账单的结果（与请求对齐）与各类账单的条数</summary>
    private sealed class PushState
    {
        public PushState(Guid userId, IReadOnlyList<BillSyncDto> bills)
        {
            UserId = userId;
            Bills = bills;
            Results = new CloudSyncPushItemResult?[bills.Count];
        }

        public Guid UserId { get; }

        public IReadOnlyList<BillSyncDto> Bills { get; }

        public CloudSyncPushItemResult?[] Results { get; }

        public int Created { get; private set; }

        public int Overwritten { get; private set; }

        public int Pulled { get; private set; }

        public int Chunks { get; set; }

        /// <summary>逐条详细记失败日志的额度，见 <see cref="MaxDetailedFailureLogs"/></summary>
        public FailureLogBudget LogBudget { get; } = new(MaxDetailedFailureLogs);

        public void Count(Outcome outcome)
        {
            switch (outcome)
            {
                case Outcome.Created:
                    Created++;
                    break;
                case Outcome.Overwritten:
                    Overwritten++;
                    break;
                default:
                    Pulled++;
                    break;
            }
        }

        /// <summary>该条账单失败；原因经 <see cref="ExceptionMessageExtensions.GetUserMessage"/> 转成面向用户的文案（与逐条处理时一致）</summary>
        public void Fail(int index, Exception error)
        {
            Results[index] = new CloudSyncPushItemResult(Bills[index].Id, Failed, null, error.GetUserMessage());
        }
    }

    /// <summary>一次推送里「逐条详细记日志」的额度：用完之后只计数（<see cref="Suppressed"/>），最后汇总成一条警告</summary>
    private sealed class FailureLogBudget
    {
        private int _remaining;

        public FailureLogBudget(int limit) => _remaining = limit;

        /// <summary>被额度挡下、没有逐条记录的条数</summary>
        public int Suppressed { get; private set; }

        /// <summary>还有额度就扣一次并返回 true（该详细记一条）；没有就计入 <see cref="Suppressed"/> 并返回 false</summary>
        public bool TryTake()
        {
            if (_remaining > 0)
            {
                _remaining--;
                return true;
            }

            Suppressed++;
            return false;
        }
    }

    /// <summary>引用与写权限校验没通过的原因，按账本 / 分类 / 支付渠道的 Id 记录；同一个 Id 的所有账单带着同一个原因失败</summary>
    private sealed class ReferenceFailures
    {
        /// <summary>补建账本失败</summary>
        public Dictionary<Guid, Exception> Ledgers { get; } = new();

        /// <summary>补建分类失败</summary>
        public Dictionary<Guid, Exception> Categories { get; } = new();

        /// <summary>补建支付渠道失败</summary>
        public Dictionary<Guid, Exception> Channels { get; } = new();

        /// <summary>账本写权限校验没通过（只读成员 / 非成员 / 账本不存在）</summary>
        public Dictionary<Guid, Exception> LedgerWrite { get; } = new();

        /// <summary>
        /// 这条账单被挡下的原因，没被挡下返回 null。
        /// 优先级与逐条处理时一致：补建账本 → 补建分类 → 补建支付渠道 → 账本写权限，取最先出问题的那一步。
        /// </summary>
        public Exception? FailureOf(BillSyncDto dto)
        {
            var ledgerId = ReferencedLedgerId(dto);
            if (ledgerId != null && Ledgers.TryGetValue(ledgerId.Value, out var ledgerError))
            {
                return ledgerError;
            }

            if (Categories.TryGetValue(dto.CategoryId, out var categoryError))
            {
                return categoryError;
            }

            if (Channels.TryGetValue(dto.PaymentChannelId, out var channelError))
            {
                return channelError;
            }

            if (ledgerId != null && LedgerWrite.TryGetValue(ledgerId.Value, out var writeError))
            {
                return writeError;
            }

            return null;
        }
    }
}
