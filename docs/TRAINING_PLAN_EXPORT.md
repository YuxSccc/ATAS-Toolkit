# 训练头寸批量导出

指标名称：**Training Plan Export V1**，分类 **Custom**。当前文件版本 **1.1.0.0**。

训练结束后点击图表右上角的「导出训练 CSV」，弹窗选择一个或多个训练时间区间，并选择保存位置。导出读取当时原生做多/做空头寸的最终状态；拖动修改的过程不另存日志。BarReplay 的做多、做空按钮生成的就是这种原生头寸。

## 安装和使用

DLL 安装位置：

```text
%APPDATA%\ATAS\Indicators\TrainingPlanExportV1.dll
```

1. 重启 ATAS，在训练图表添加 `Training Plan Export V1`。
2. 加载所需历史数据，用 BarReplay 或原生多空头寸工具做训练。训练与导出使用同一品种、同一图表周期。
3. 点击右上角「导出训练 CSV」。按钮与 BarReplay 重叠时，可以在指标设置修改 `Button top offset` / `Button right offset`。
4. 在弹窗修改开始、结束时间；不同训练片段分别添加一行。默认区间来自当前可见图表；再次打开时沿用本指标实例上一次确认的区间。
5. 手动创建原生多空头寸时，「左锚点后移根数」保持默认 `0`，再点击「选择保存位置并导出」。旧实例或模板若保留了 `3`，需自行改为 `0`。CSV 使用 UTF-8 BOM，便于 Excel 读取中文。

时间按**图表时区**填写，支持 `yyyy-MM-dd HH:mm:ss`、`yyyy-MM-dd HH:mm`、`yyyy-MM-dd`。只填日期代表当天 `00:00:00`。区间含开始和结束，因此不同区间不能重叠或共用同一边界时刻。

旧头寸无需删除：按**计划生效起点**筛选归属区间。每笔计划只在其所属区间内寻找入场和出场，不会跨到另一个训练区间。也可勾选「仅导出打开窗口前选中的头寸」，与时间筛选一起生效；默认不包含隐藏头寸。区间名称和起止时间只用于本次筛选、限制观察期限，**不写入 CSV**。

弹窗打开时会拍下头寸和已加载 K 线的快照。结束后修改图形，需要再次导出才会进入新 CSV。

## 计划起点和挂单入场

默认将原生头寸的**左侧时间锚点所在 K 线开盘**作为计划生效起点。包含起点根，向后查找第一根 `Low <= 入场价 <= High` 的完整 K 线，视为模拟入场。入场价采用图形当前的入场线，挂单等待期间触及 TP/SL 不产生出场结果。

例如左锚点为 20:00，21:00 那根 K 线才第一次覆盖入场价：计划起点记录 20:00，入场根起点记录 21:00，并单独记录等待根数、估算等待秒数。计划起点不等于入场时间。

“创建起点”是图形的历史时间锚点，**不是实际点击创建控件的电脑时间**。事后导出时，本机原生控件没有可恢复的真实创建时间；拖动左锚点也会改变本次导出的计划起点。

若触及根开盘恰好等于入场价，入场模型时间取开盘，标记 `bar_open_model`；盘中触及取该根收盘作为估算，标记 `bar_close_estimate`，同时保留该根开盘、收盘边界供后续分析。等待和持有秒数也受此精度限制，并非逐笔成交计时。

原生画图没有提供挂单类型，本版使用价格触及模型，不推断 Limit/Stop 类型。若跳空越过入场线，但整根高低区间没有覆盖入场价，模型不会确认成交；真实挂单可能已经成交，不能把这个简化模型视为经纪商成交还原。

### 旧 BarReplay 图形

「左锚点后移根数」用于校正旧图形的左延伸，校正后的起点仍需要寻找首次入场价触及：

| 生成头寸时的方式 | 导出「左锚点后移根数」 |
| --- | --- |
| 原版 BarReplay 默认左延伸 3 根 | `3` |
| BarReplay 左延伸设为 0 | `0` |
| 手动画图，左锚点是计划生效起点 | `0`（默认） |

BarReplay 没有在图形里保存单独的原始入场索引，所以这里需要明确这个规则。后移根数应与**生成那批图形时**的左延伸设置一致；修改 BarReplay 设置不会改写旧图形。不同偏移的图形请分批选择导出。

BarReplay 在已加载历史最前几根会把左锚点截断到第一根，统一加 3 无法还原这些头寸。需要人工核对；新训练建议将 BarReplay 左延伸设为 0，导出也填 0。尽量在加载足够早的历史之后开始训练，避免这个问题。

左侧锚点不在已加载历史内、后移超出数据，或非时间图中同一时间戳对应多根 K 线时，会报告无法唯一定位计划起点，不猜测归属区间。导出完成弹窗会显示这类头寸数量。起点根尚未完成时保留为 `PENDING`，不假设已进场。

## 出场判断

读取图形当前的入场、止盈和止损线。**右侧时间边界仅保留作参考，不控制出场**，因此无需把图形拉到实际结束位置。

- 价格触及入场线以后才检查出场。入场根也检查，但对入场与阈值触及的先后关系单独判断。
- 遇到首根触及 TP 或 SL 的 K 线就停止扫描。
- 多单向上触及 TP、向下触及 SL；空单相反。等于阈值也算触及。
- 只检查完整且收盘时间不晚于所属区间结束的 K 线。跨过区间结束的半根 K 线整体排除，防止读到范围外的走势。
- 一根 K 线内同时碰到 TP、SL 时，统一记 `AMBIGUOUS_BOTH`，不猜胜负；出场、收益和持有时长留空，保留首次双触及所在 K 线。
- 入场根仅触及一个阈值时，若开盘恰好等于入场价，或阈值位于开盘相对入场线的另一侧，或收盘已越过该阈值，可以证明发生过入场后的触及；否则记 `AMBIGUOUS_ENTRY`。例如先碰到 TP 再回落入场，不能直接记盈利。
- 已在之前 K 线进场、当前根仅触及一个阈值时：若开盘已越过 SL，按开盘价作为模型出场价；若开盘已越过 TP，保守按计划 TP 价计算。
- 尚未触及入场价记 `PENDING`，入场时间、出场和收益留空；已经进场但尚未触及 TP/SL 记 `OPEN`，实际出场、收益、持有时长留空。两种状态都保留计划入场、TP、SL 价位。
- 止盈止损方向无效时保留行，记 `INVALID_PLAN`，不计算结果。

普通盘中触及只能知道发生在哪根 K 线，因此 `exit_time_utc` 使用该根收盘时间，`exit_time_resolution=bar_close_estimate`；跳空模型使用开盘时间，标记 `bar_open_model`。持有秒数由这些时间相减得到。当前版本没有使用逐笔成交恢复准确盘中时刻或双触及顺序。

时间图按周期计算收盘边界；非时间图使用该根 `LastTime`，并保守排除最后一根。导出使用当前已加载的数据，不自动下载历史。BarReplay 只是遮挡图表，它的遮挡终点不代替导出区间终点。

## CSV 主要字段

每个原生头寸 ID 一行，同一对象不会因多个区间重复导出。CSV 不含导出范围字段。

| 字段 | 含义 |
| --- | --- |
| `instrument`, `chart_type`, `timeframe`, `tick_size` | 快照图表和最小价格变动 |
| `object_id`, `side` | 原生对象 ID、`BUY` / `SELL` |
| `plan_start_time_utc`, `plan_start_time_chart` | 图形左锚点校正后的计划生效起点 |
| `entry_time_utc`, `entry_time_chart`, `entry_time_resolution` | 模拟触及入场的时间及估算规则；尚未进场为空 |
| `entry_bar_open_utc`, `entry_bar_close_utc` | 首次覆盖入场价的 K 线起止边界 |
| `waiting_seconds`, `waiting_bars` | 从计划起点到入场的估算秒数、K 线索引差；尚未进场为空 |
| `entry_price`, `stop_price`, `target_price` | 图形最终计划价位，未出场也保留 |
| `planned_risk_ticks`, `planned_reward_ticks` | 初始风险、潜在收益的 ticks |
| `status` | `TP` / `SL` / `PENDING` / `OPEN` / `AMBIGUOUS_BOTH` / `AMBIGUOUS_ENTRY` / `INVALID_PLAN` |
| `exit_reason`, `exit_time_utc`, `exit_time_chart`, `exit_price` | 已确认模型出场；未出场或无法确定时为空 |
| `exit_time_resolution` | 出场时间采用的估算规则 |
| `first_touch_bar_open_utc`, `first_touch_bar_close_utc` | 首次触及所在根；双触及也保留 |
| `holding_seconds`, `holding_bars` | 已确认模型出场的估算持有秒数、入场与出场 K 线索引差；同根出场后者为 0 |
| `pnl_ticks_gross`, `r_multiple_gross` | 每份计划的毛 ticks、收益/初始风险；不含手续费和通常成交滑点 |
| `observed_until_utc`, `observed_bars`, `coverage` | 实际检查到哪里、从计划起点开始共检查多少根、数据覆盖情况 |
| `mfe_ticks_ohlc_upper_bound`, `mae_ticks_ohlc_upper_bound` | 从入场根到首次出场阈值触及根的整根 OHLC 极值上界，可能包括入场前、出场后的走势，不能当作精确持仓内 MFE/MAE；未进场为 0 |
| `visual_left_utc`, `visual_right_utc`, `entry_offset_bars` | 原图锚点和使用的入场校正 |
| `chart_utc_offset_hours`, `captured_utc`, `note` | 图表时差、快照时刻、计算说明 |

`coverage` 的 `range_end_reached` 表示完整观察到范围终点；`loaded_history_ends_before_range` 表示加载历史不足；`partial_end_bar_excluded` / `forming_bar_excluded` 表示排除了边界半根 / 尚未完成的 K 线；`range_end_before_next_bar` 表示下一根起点已到或超过观察终点。它们可能伴随 `PENDING` 或 `OPEN`，需要在后续统计时区分。`first_touch_found` 表示已找到首次出场阈值触及，`not_evaluated` 表示计划无效。

UTC 时间带 `Z`，`*_chart` 按导出时图表的 UTC 小时偏移显示，不包含历史夏令时规则。数值固定使用小数点。这里导出的是画图计划，不包含实际订单数量和经纪商成交记录，因此不计算总手数盈亏或美元净收益。

## 构建与验证

```powershell
dotnet build atas_training_export/AtasTrainingExport.csproj -c Release
dotnet run --project tests/training_export_smoke/TrainingExportSmoke.csproj -- 'D:\ATAS Platform\OFT.Platform.Core.dll'
dotnet run --project tests/training_export_ui_smoke/TrainingExportUiSmoke.csproj
```

指标通过只读反射读取本机原生 `DrawingPosition`，不修改图形、不提交交易。ATAS 内部接口升级后可能需要适配；读取失败会弹出错误，避免静默生成错误结果。已做独立计算、CSV、WPF 布局和本机 DLL 成员检查，实际图表中的按钮和导出流程仍需首次使用确认。
