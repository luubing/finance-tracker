using FinanceTracker.Api.Services;
using FinanceTracker.Core.Entities;
using FinanceTracker.Core.Enums;
using FinanceTracker.Core.Exceptions;
using FinanceTracker.Core.Interfaces;
using FinanceTracker.Core.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinanceTracker.Api.Controllers;

/// <summary>
/// 同步控制器（云端账单的推送/拉取，供客户端调用）
/// </summary>
public class SyncController : BaseApiController
{
    private readonly IApplicationDbContext _context;
    private readonly ILedgerMemberService _ledgerMemberService;
    private readonly ILogger<SyncController> _logger;

    /// <param name="logger">日志；可省略（单元测试直接 new 控制器时），省略时不记日志</param>
    public SyncController(
        IApplicationDbContext context,
        ILedgerMemberService ledgerMemberService,
        ILogger<SyncController>? logger = null)
    {
        _context = context;
        _ledgerMemberService = ledgerMemberService;
        _logger = logger ?? NullLogger<SyncController>.Instance;
    }

    /// <summary>
    /// 批量推送账单到云端，服务端按 UpdatedAt 做“后写入优先”冲突裁决。
    /// 账单按批处理（引用与写权限去重校验、一批一次保存），不会再因为账单多而拖过客户端的请求超时；
    /// 单条账单失败（如外键 / 校验错误）只影响该条，不中止整批推送。处理细节见 <see cref="BillPushProcessor"/>。
    /// </summary>
    /// <param name="request">待推送的账单列表</param>
    /// <param name="cancellationToken">请求被放弃（客户端超时 / 断开）时取消，不再继续处理剩下的账单</param>
    /// <returns>每个账单的冲突裁决结果</returns>
    [HttpPost("push")]
    public async Task<IActionResult> Push([FromBody] SyncPushRequest request, CancellationToken cancellationToken = default)
    {
        var userId = GetUserId();
        var processor = new BillPushProcessor(_context, _ledgerMemberService, _logger);

        var response = await processor.ProcessAsync(userId, request?.Bills ?? new List<BillSyncDto>(), cancellationToken);
        return Ok(response);
    }

    /// <summary>
    /// 拉取云端账单更新（since 为空则返回该用户的全部云端账单）
    /// </summary>
    /// <param name="request">拉取条件</param>
    /// <returns>云端账单列表</returns>
    [HttpPost("pull")]
    public async Task<IActionResult> Pull([FromBody] SyncPullRequest? request)
    {
        var userId = GetUserId();
        var since = request?.Since;

        // 共享账本范围：用户作为生效成员参与的账本（成员可拉取账本内全部成员的账单，只读展示）
        var sharedLedgerIds = await _context.LedgerMembers
            .Where(m => m.UserId == userId && m.Status == LedgerMemberStatus.Active && !m.IsDeleted)
            .Select(m => m.LedgerId)
            .ToListAsync();

        // IgnoreQueryFilters：软删除的账单也要返回，删除操作才能同步到其他设备
        // （客户端会按 IsDeleted 标记本地数据，全局过滤由客户端各页面自行处理）
        var query = _context.Bills.IgnoreQueryFilters()
            .Where(b => b.UserId == userId ||
                (b.LedgerId != null && sharedLedgerIds.Contains(b.LedgerId.Value)));
        if (since.HasValue)
        {
            query = query.Where(b => b.UpdatedAt >= since.Value);
        }

        // Include 导航属性：让 DTO 携带分类/渠道/账本信息，客户端据此"缺则补建"
        var bills = await query
            .OrderBy(b => b.UpdatedAt)
            .Include(b => b.Category)
            .Include(b => b.PaymentChannel)
            .Include(b => b.Ledger)
            .ToListAsync();

        return Ok(new SyncPullResponse
        {
            Bills = bills.Select(BillSyncDto.FromEntity).ToList()
        });
    }

    /// <summary>
    /// 拉取账本成员关系（客户端缓存，用于本地账单可见性判定与"我的共享账本"展示）
    /// </summary>
    [HttpPost("ledgermembers/pull")]
    public async Task<IActionResult> PullLedgerMembers([FromBody] LedgerMemberSyncPullRequest? request)
    {
        var userId = GetUserId();
        var since = request?.Since;

        // 历史账本懒补 Owner 成员行（幂等）：共享功能上线前创建的账本尚无成员行，
        // 不补齐的话下面按成员行过滤的查询拉不到自己账本的 Owner 行，
        // 客户端本地缓存将永远缺失 Owner 身份（成员列表/邀请入口不可用）
        var ownedLedgerIds = await _context.Ledgers
            .Where(l => l.UserId == userId && !l.IsDeleted)
            .Select(l => l.Id)
            .ToListAsync();

        foreach (var ownedLedgerId in ownedLedgerIds)
        {
            await _ledgerMemberService.EnsureOwnerMemberRowAsync(ownedLedgerId);
        }

        // 我参与的成员关系（含待确认邀请）+ 我所在共享账本的全部成员关系（展示成员列表用）。
        // 注意：必须排除已删除（被移除/退出/拒绝）的成员关系，否则被移除成员仍可拉取该账本的成员列表（信息泄露）
        var myLedgerIds = await _context.LedgerMembers
            .Where(m => m.UserId == userId && !m.IsDeleted)
            .Select(m => m.LedgerId)
            .ToListAsync();

        var query = _context.LedgerMembers
            .Where(m => m.UserId == userId ||
                (m.Status == LedgerMemberStatus.Active && !m.IsDeleted && myLedgerIds.Contains(m.LedgerId)));

        if (since.HasValue)
        {
            query = query.Where(m => m.UpdatedAt >= since.Value);
        }

        var members = await query
            .OrderBy(m => m.UpdatedAt)
            .Include(m => m.User)
            .Include(m => m.Ledger)
            .ToListAsync();

        return Ok(new LedgerMemberSyncPullResponse
        {
            Members = members.Select(LedgerMemberSyncDto.FromEntity).ToList()
        });
    }

    /// <summary>
    /// 批量推送自定义分类到云端（服务端按 UpdatedAt 做“后写入优先”裁决；不允许覆盖预设或他人数据）
    /// </summary>
    [HttpPost("categories/push")]
    public async Task<IActionResult> PushCategories([FromBody] CategorySyncPushRequest request)
    {
        var userId = GetUserId();
        var results = new List<CategorySyncItemResult>();

        foreach (var dto in request?.Categories ?? new List<CategorySyncDto>())
        {
            try
            {
                var existing = await _context.Categories
                    .IgnoreQueryFilters()
                    .FirstOrDefaultAsync(c => c.Id == dto.Id);

                if (existing == null)
                {
                    var entity = dto.ToEntity(userId);
                    _context.Categories.Add(entity);
                    await _context.SaveChangesAsync();
                    results.Add(new CategorySyncItemResult(dto.Id, "pushed"));
                }
                else if (existing.UserId != userId || existing.IsPreset)
                {
                    // 同 Id 但归属他人或是预设：拒绝覆盖（防越权）
                    results.Add(new CategorySyncItemResult(dto.Id, "skipped",
                        CategorySyncDto.FromEntity(existing), "数据归属其他用户或预设"));
                }
                else if (dto.UpdatedAt >= existing.UpdatedAt)
                {
                    // 内容一致时跳过写入，避免 UpdatedAt 被无意义刷新
                    if (!dto.ContentEquals(existing))
                    {
                        dto.ApplyTo(existing);
                        await _context.SaveChangesAsync();
                    }
                    results.Add(new CategorySyncItemResult(dto.Id, "pushed"));
                }
                else
                {
                    // 云端版本更新 → 返回权威数据，客户端据此覆盖本地
                    results.Add(new CategorySyncItemResult(dto.Id, "pulled", CategorySyncDto.FromEntity(existing)));
                }
            }
            catch (Exception ex)
            {
                results.Add(new CategorySyncItemResult(dto.Id, "failed", null, ex.GetUserMessage()));
                if (_context is DbContext dbContext)
                {
                    foreach (var entry in dbContext.ChangeTracker.Entries())
                    {
                        if (entry.State == EntityState.Added || entry.State == EntityState.Modified)
                        {
                            entry.State = EntityState.Detached;
                        }
                    }
                }
            }
        }

        return Ok(new CategorySyncPushResponse { Results = results });
    }

    /// <summary>
    /// 拉取云端自定义分类（含软删除，删除操作借此同步到其他设备）
    /// </summary>
    [HttpPost("categories/pull")]
    public async Task<IActionResult> PullCategories([FromBody] CategorySyncPullRequest? request)
    {
        var userId = GetUserId();
        var since = request?.Since;

        var query = _context.Categories
            .IgnoreQueryFilters()
            .Where(c => c.UserId == userId && !c.IsPreset);

        if (since.HasValue)
        {
            query = query.Where(c => c.UpdatedAt >= since.Value);
        }

        var categories = await query
            .OrderBy(c => c.UpdatedAt)
            .ToListAsync();

        return Ok(new CategorySyncPullResponse
        {
            Categories = categories.Select(CategorySyncDto.FromEntity).ToList()
        });
    }

    /// <summary>
    /// 批量推送自定义支付渠道到云端（服务端按 UpdatedAt 做“后写入优先”裁决；不允许覆盖预设或他人数据）
    /// </summary>
    [HttpPost("paymentchannels/push")]
    public async Task<IActionResult> PushPaymentChannels([FromBody] PaymentChannelSyncPushRequest request)
    {
        var userId = GetUserId();
        var results = new List<PaymentChannelSyncItemResult>();

        foreach (var dto in request?.PaymentChannels ?? new List<PaymentChannelSyncDto>())
        {
            try
            {
                var existing = await _context.PaymentChannels
                    .IgnoreQueryFilters()
                    .FirstOrDefaultAsync(c => c.Id == dto.Id);

                if (existing == null)
                {
                    var entity = dto.ToEntity(userId);
                    _context.PaymentChannels.Add(entity);
                    await _context.SaveChangesAsync();
                    results.Add(new PaymentChannelSyncItemResult(dto.Id, "pushed"));
                }
                else if (existing.UserId != userId || existing.IsPreset)
                {
                    // 同 Id 但归属他人或是预设：拒绝覆盖（防越权）
                    results.Add(new PaymentChannelSyncItemResult(dto.Id, "skipped",
                        PaymentChannelSyncDto.FromEntity(existing), "数据归属其他用户或预设"));
                }
                else if (dto.UpdatedAt >= existing.UpdatedAt)
                {
                    // 内容一致时跳过写入，避免 UpdatedAt 被无意义刷新
                    if (!dto.ContentEquals(existing))
                    {
                        dto.ApplyTo(existing);
                        await _context.SaveChangesAsync();
                    }
                    results.Add(new PaymentChannelSyncItemResult(dto.Id, "pushed"));
                }
                else
                {
                    // 云端版本更新 → 返回权威数据，客户端据此覆盖本地
                    results.Add(new PaymentChannelSyncItemResult(dto.Id, "pulled", PaymentChannelSyncDto.FromEntity(existing)));
                }
            }
            catch (Exception ex)
            {
                results.Add(new PaymentChannelSyncItemResult(dto.Id, "failed", null, ex.GetUserMessage()));
                if (_context is DbContext dbContext)
                {
                    foreach (var entry in dbContext.ChangeTracker.Entries())
                    {
                        if (entry.State == EntityState.Added || entry.State == EntityState.Modified)
                        {
                            entry.State = EntityState.Detached;
                        }
                    }
                }
            }
        }

        return Ok(new PaymentChannelSyncPushResponse { Results = results });
    }

    /// <summary>
    /// 拉取云端自定义支付渠道（含软删除，删除操作借此同步到其他设备）
    /// </summary>
    [HttpPost("paymentchannels/pull")]
    public async Task<IActionResult> PullPaymentChannels([FromBody] PaymentChannelSyncPullRequest? request)
    {
        var userId = GetUserId();
        var since = request?.Since;

        var query = _context.PaymentChannels
            .IgnoreQueryFilters()
            .Where(c => c.UserId == userId && !c.IsPreset);

        if (since.HasValue)
        {
            query = query.Where(c => c.UpdatedAt >= since.Value);
        }

        var channels = await query
            .OrderBy(c => c.UpdatedAt)
            .ToListAsync();

        return Ok(new PaymentChannelSyncPullResponse
        {
            PaymentChannels = channels.Select(PaymentChannelSyncDto.FromEntity).ToList()
        });
    }

    /// <summary>
    /// 批量推送账本到云端，服务端按 UpdatedAt 做"后写入优先"冲突裁决
    /// </summary>
    /// <param name="request">待推送的账本列表</param>
    /// <returns>每个账本的冲突裁决结果</returns>
    [HttpPost("ledgers/push")]
    public async Task<IActionResult> PushLedgers([FromBody] LedgerSyncPushRequest request)
    {
        var userId = GetUserId();
        var results = new List<LedgerSyncItemResult>();

        foreach (var dto in request?.Ledgers ?? new List<LedgerSyncDto>())
        {
            try
            {
                var existing = await _context.Ledgers
                    .IgnoreQueryFilters()
                    .FirstOrDefaultAsync(l => l.Id == dto.Id);

                if (existing == null)
                {
                    var entity = dto.ToEntity(userId);
                    // OwnerId 只用于"拉取"方向（共享账本拉到成员端时标明真正的所有者）。
                    // 推送时所有者必须以 JWT 为准：客户端自报的是它本地库里的用户 Id，
                    // 在云端既不存在（外键失败，账本推不上来），也可能被伪造成别人的 Id（把账本建到别人名下）
                    entity.UserId = userId;
                    _context.Ledgers.Add(entity);
                    await _context.SaveChangesAsync();
                    results.Add(new LedgerSyncItemResult(dto.Id, "pushed"));
                }
                else if (existing.UserId != userId)
                {
                    // 同 Id 但归属他人：拒绝覆盖（防越权）
                    results.Add(new LedgerSyncItemResult(dto.Id, "skipped",
                        LedgerSyncDto.FromEntity(existing), "数据归属其他用户"));
                }
                else if (dto.UpdatedAt >= existing.UpdatedAt)
                {
                    // 内容一致时跳过写入，避免 UpdatedAt 被无意义刷新
                    if (!dto.ContentEquals(existing))
                    {
                        dto.ApplyTo(existing);
                        await _context.SaveChangesAsync();
                    }
                    results.Add(new LedgerSyncItemResult(dto.Id, "pushed"));
                }
                else
                {
                    // 云端版本更新 → 返回权威数据，客户端据此覆盖本地
                    results.Add(new LedgerSyncItemResult(dto.Id, "pulled", LedgerSyncDto.FromEntity(existing)));
                }
            }
            catch (Exception ex)
            {
                results.Add(new LedgerSyncItemResult(dto.Id, "failed", null, ex.GetUserMessage()));
                if (_context is DbContext dbContext)
                {
                    foreach (var entry in dbContext.ChangeTracker.Entries())
                    {
                        if (entry.State == EntityState.Added || entry.State == EntityState.Modified)
                        {
                            entry.State = EntityState.Detached;
                        }
                    }
                }
            }
        }

        return Ok(new LedgerSyncPushResponse { Results = results });
    }

    /// <summary>
    /// 拉取云端账本（含软删除，删除操作借此同步到其他设备）
    /// </summary>
    [HttpPost("ledgers/pull")]
    public async Task<IActionResult> PullLedgers([FromBody] LedgerSyncPullRequest? request)
    {
        var userId = GetUserId();
        var since = request?.Since;

        // 共享账本范围：用户作为生效成员参与的账本（成员端拉取账本实体，用于本地外键与展示）
        var sharedLedgerIds = await _context.LedgerMembers
            .Where(m => m.UserId == userId && m.Status == LedgerMemberStatus.Active && !m.IsDeleted)
            .Select(m => m.LedgerId)
            .ToListAsync();

        var query = _context.Ledgers
            .IgnoreQueryFilters()
            .Where(l => l.UserId == userId || sharedLedgerIds.Contains(l.Id));

        if (since.HasValue)
        {
            query = query.Where(l => l.UpdatedAt >= since.Value);
        }

        var ledgers = await query
            .OrderBy(l => l.UpdatedAt)
            .ToListAsync();

        return Ok(new LedgerSyncPullResponse
        {
            Ledgers = ledgers.Select(LedgerSyncDto.FromEntity).ToList()
        });
    }
}

