namespace FinanceTracker.Core.Models;

/// <summary>
/// 批量创建账单（<see cref="Interfaces.IBillService.CreateBillsAsync"/>）的结果。
/// 批量也是「部分成功」语义：成功的账单已经入库，失败的账单逐条列出原因，一条坏账单不拖累其它账单。
/// </summary>
/// <param name="SuccessCount">成功入库的账单条数</param>
/// <param name="Failures">失败的账单，按它在输入列表里的位置从小到大排列</param>
public sealed record BillBatchResult(int SuccessCount, IReadOnlyList<BillBatchFailure> Failures);

/// <summary>
/// 批量创建里失败的一条账单
/// </summary>
/// <param name="Index">它在输入列表里的位置（从 0 起）</param>
/// <param name="Error">
/// 失败原因：引用（用户 / 分类 / 支付渠道 / 账本）校验没过时是 <see cref="ArgumentException"/>（提示文案可直接给用户看），
/// 入库被数据库拒绝时是数据库层的异常（经 <c>GetUserMessage()</c> 翻译后给用户看）
/// </param>
public sealed record BillBatchFailure(int Index, Exception Error);
