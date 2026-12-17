# Training Replay · 手动复盘

在 ATAS 的 **Custom** 分类中选择 **Training Replay · 手动复盘**。它只做图上模拟，不提交、修改或撤销交易账户的订单。使用已加载的秒、分钟、小时或日线时间图。建议先用 GC M5。

## 开始一轮训练

1. 只加载一个 `AtasTrainingReplay.dll`。旧的 BarReplay 和 Training Plan Export V1 已整合到同一训练流程，旧模板如仍有这两项可移除。无需开启 ATAS 的交易回放模式。
2. 左下角点「选起点」，再点击**最后一根允许看见的 K 线**。也可以点「继续」恢复上次位置。首次没有记录时，「开始」默认显示前 275 根，尽可能留一根供推进。想直接跳到指定时间，可在指标设置中填写「起点（北京时间）」，格式为 `yyyy-MM-dd HH:mm`，取当时已收盘的最后一根。
3. 点「+1」揭示下一根。也可按「−1」回退或「+5」推进五根。收起面板后保留单步前进和后退。行情只随手动操作推进。面板上的时间为当前最后一根的**收盘时间**，统一使用北京时间。
4. 点「做多」或「做空」，再在主图任意横向位置点选价格。入场线自动对齐价格最小跳动，左侧固定在当前最后一根。想在收盘直接进场就点「按当前收盘价进场」。右键或「取消」可放弃本次选价。
5. 拖蓝线平移整笔计划，拖红线调整止损，拖绿线调整止盈。初始止盈 40 跳，止损 20 跳，区域宽 6 根，可在设置中修改。选中时，三条线分别标出止盈跳数、方向及目标 R 倍数、止损跳数。中间标签时间是作出决策的北京时间。比如止盈 40 ticks、止损 20 ticks 时显示 2.00R，表示计划盈利距离为风险距离的两倍。
6. 「统计」直接看净值、多空次数、胜率、盈亏比和逐笔夏普。需要筛选时，在统计窗口点「调整区间」，选好后点「查看统计」。右上角「导出 CSV」会直接保存当前统计所用的计划明细，包含未平仓、已撤和有歧义的记录，沿用当前区间和筛选，不再查询逐笔。**先统计再退出**。回放中只使用已揭示的完整 K 线，后退时关闭旧统计并重新计算选中计划。退出会解除遮罩，允许统计全图已加载的完整 K 线，进度和模拟计划仍会保留。

在「统计」上按下并松开即可打开窗口，移出按钮再松开可取消。统计窗口跟随发起操作的图表，可同时操作图表。若无法识别图表所属窗口，统计窗口会在任务栏单独显示。

默认统计包含图上已有的 ATAS 原生多空头寸。若只想检查当前训练组的自建计划，关闭「统计包含原生多空头寸」。原生图形只读取方向、价格、锚点及筛选状态。新计划由本指标绘制，没有原生结果箭头。**它不会隐藏其他原生图形已有的箭头**。

## 选择、撤单与删除

- 「模拟计划 → 区域透明度（%）」默认 91%，数值越大，止盈和止损底色越淡。选中或悬停的一笔会加深显示。设为 100% 可隐藏全部模拟计划底色，仍能点选区域、拖动价格线和查看跳数。
- 点击模拟计划的色块或横线选中。多个区域重叠时，连续点击交叠的色块内部可轮换选择，避开可拖动的横线。选中后横线右端显示方块。点击空白处或按 Esc 取消选择。没有选中时，指向色块也能看到跳数和盈亏比。
- **撤单** 只在回放中选中「等待入场」的挂单时启用。撤单时间为当前揭示的最后一根收盘时间，已撤计划淡化，后续不会再触发入场。统计单列「已撤单」，CSV 保留 `CANCELLED` 状态和 `cancel_time_utc8`，不计盈亏。回退至撤单之前仍按等待入场处理。已入场的计划不能撤单，没有提前平仓功能。
- **Delete** 删除当前选中且可见的模拟计划，包括从 CSV 恢复的计划。先在图上选中目标再按键。没有选中模拟计划时，键盘操作交给 ATAS 处理。
- **Ctrl+Z** 和面板**「还原」**共用最近 32 步模拟编辑历史。可撤销新建、移动入场或止盈止损、撤单和删除。恢复误删不需要先选中计划。一次拖动在松手时记一步，在拖动中按 Ctrl+Z 仅取消预览。每次按下撤销一步，长按不会连续撤销。
- 仅在当前图表接收按键时处理 Ctrl+Z。切换到原生画线、在图表空白处按下鼠标或检测到原生图形变化后，快捷键交还 ATAS。要单独撤销更早的模拟操作，请点面板「还原」。推进、后退、退出、切换训练组或重载都会清空模拟编辑历史。
- 录制中完成撤销会留下 `action=Undo` 和计划变更。取消拖动预览记作 `action=CancelDrag`。只回退模拟计划，行情位置、已记录的操作和语音保持不变。

## 隐藏计划

展开左下角面板，点右下角的「隐藏计划」即可隐藏本插件的所有模拟计划，包含价格线、文字和拖动手柄。点「显示计划」恢复。设置中也可切换「模拟计划 → 隐藏全部交易计划」。

隐藏会取消当前选中和未提交的拖动。在显示前无法新建、拖动、撤单、删除或撤销模拟计划。推进、统计、导出、录制仍可用。计划数据和「只看结果」设置保留，原生画线、原生头寸和其他指标不受影响。从 1.5.0 起，录制用 `tool.hidePlans` 保存显示状态。

## 只看结果与分盘统计

展开左下角面板，在「收起」旁点击 **只看结果**。蓝色表示开启，默认关闭。该开关也可以在「模拟计划」中设置。

- 只改变本指标的模拟计划，包括从 CSV 恢复的计划。多单、空单都按结果着色。止盈保留入场线和绿色止盈区，止损保留入场线和红色止损区。位置和宽度维持原计划的设置，色块宽度不表示持仓时间。
- 待入场、持仓中、撤单、结果未确定或逐笔核对中的计划保留原样。回退到平仓前会恢复两侧。隐藏侧的色块、价格线和拖动手柄都不响应点击。拖动已有价格线时临时显示完整计划，若要直接调整隐藏侧，请先关闭开关。
- 打开「统计」，净值曲线默认按北京时间的平仓时刻显示，悬停可查看具体结算点。可切换「按笔数」。下方默认按入场时间分亚、欧、美盘，亦可切回「按方向」。详见[训练统计](TRAINING_PLAN_EXPORT.md#训练统计)。

自 1.4.0 起，录制的 `tool.resultsOnly` 保存开关状态，`tool.resultSides` 保存已确定的单侧结果。离线复盘和重新截图按当时记录绘制。旧会话没有这些字段时，继续显示两侧。

## 收盘决策与冲突 K 线

左锚点收盘才生效。入场价等于该根收盘价时按收盘入场，其他价格视为等待触价的挂单。从下一根开始检查入场及止盈止损。图形右边界只决定显示宽度，持仓一直跟踪到首次出场或本次统计截止。跳空完全跳过挂单价时不假设成交。

普通 K 线直接用开高低收判断。以下顺序冲突才需要核对逐笔。

- 持仓后同一根 K 线既触及止盈又触及止损。
- 挂单入场当根触及止盈或止损，开高低收无法确定是在入场前还是入场后触及。两边都触及也会核对。

只在该根的左闭右开时间区间内按时间处理成交。入场前途经的出场价格忽略，入场后第一次触及止盈或止损才结算。当根未出场便继续持仓。缺少可靠顺序时，保留 `AMBIGUOUS_ENTRY` 或 `AMBIGUOUS_BOTH`，不计盈亏，不用后续 K 线反推。

1. 优先只读 `E:\ATASExports\Level1\品种\atas_export_品种_yyyyMMdd.csv`，按 UTC 时间定位局部记录。目录可改作品种目录，留空则跳过本地读取。不会在该目录补文件。
2. 本地缺失或不匹配时，默认在后台向 ATAS 请求该根时间范围，使用成交组中的子逐笔。可关闭「缺失时向 ATAS 查询冲突 K 线」。ATAS 内部的加载粒度和可用历史由平台及行情源决定。
3. 核对开、高、低、收和总成交量。若同一时间戳内顺序会改变结果且无法确认，不按 CSV 行号猜测。相同冲突 K 线在一次统计中复用，同一图表实例另有内存缓存，最多 48 根和 25 万条成交。刷新重算会清空该缓存。
4. 查询失败后，单步推进在 30 秒内不会反复请求该根。手动点「统计」会重新尝试。在 ATAS 返回上一笔请求前，不会提交第二笔请求。

CSV 的 `entry_time_resolution` 和 `exit_time_resolution` 分别标识时间来源。`level1_tick` 是本地逐笔，`atas_tick` 是 ATAS 子逐笔，`bar_close_estimate` 为普通 K 线的收盘时间估计。入场和出场可使用不同来源。时间字段使用 UTC+8。统计按模拟触价计算，不反映真实队列、部分成交与交易成本。净值和其他字段见[训练统计与头寸导出](TRAINING_PLAN_EXPORT.md#训练统计)。

## 存储与显示边界

- 训练记录位于 `%LOCALAPPDATA%\AtasTrainingReplay`。从 1.6.0 起，「回放 → 按加载日期自动分组」默认开启。品种、图表类型、周期相同的情况下，ATAS 自定义日期的开始日或结束日改一天就会进入另一份训练。没有存档时直接选起点，切回原区间可接上原进度与模拟单。拖动、缩放、推进和回退都不会新建训练。切换历史前先结束录制。
- 固定区间按 ATAS 日期选择框的首尾两天保存，包含无成交的日期。实际首根 K 线可能在前一个 UTC 日。选择「最近 N 天」等滚动范围时，按加载时首尾 K 线的北京时间日期分组，重载后可能变动。想固定一段训练，请选自定义日期。在「回放 → 当前训练」核对区间。
- 同区间的多个窗口共享一份进度，另一窗口已保存时会拒绝覆盖，刷新后可重新读取。旧手动组可关闭自动分组并填写「训练组（手动）」读取。自动日期组使用 `dates:yyyy-MM-dd..yyyy-MM-dd`，与旧编号分开。录制、ATAS 全局画线和原生头寸不跟随模拟计划分组。
- 从 CSV 恢复时保留原订单 ID、方向、左右锚点和三个价位。恢复的区域按原宽度显示。统计和导出时跳过同 ID 的原生头寸，避免重复。删除恢复的计划后，旧原生图形也不会重新进入本训练组的统计。
- 仅在手动组没有截止记录时，可从本机旧版 BarReplay 的活动进度读取同品种截止时间作为「继续」的位置。旧状态文件、ATAS 原生绘图和交易日志都不会被改写。
- 该指标在主图遮住后续行情，推进时尝试让视口跟随。若提示手动滚动，可平移到回放位置。其他副图、悬停信息、原生图形、其他指标仍可能显示后续数据，盲练时建议在单独的训练图上停用会泄露结果的图层。

## 分段录制

进入手动复盘后，左下角才会显示录制按钮。正常训练、加载指标和恢复进度都不会自动录制。

| 按钮 | 作用 |
| --- | --- |
| 录制＋麦 | 开始记录这张训练图的操作、已揭示行情和视口，同时尝试打开 Windows 默认麦克风。看面板的「麦开」或「麦失败」确认状态。麦克风不可用时仍可保留图表记录。 |
| 暂停录制 | 停止采集操作、参考图和声音。可以继续练习，暂停中的操作不会回填。离开电脑前请主动暂停，切换窗口或收起面板不等于暂停。 |
| 续录＋麦 | 在原会话中新开片段。先采集当前图表并写入检查点，随后重新打开麦克风并使用新的 WAV 文件。 |
| 结束录制 | 结束当前会话，仍可继续手动复盘。「退出」、切换图表品种或周期、重算或卸载指标也会结束录制。 |

「训练录制」设置中的「最近录制位置」可查看本次文件夹。每次开始都会创建独立目录，目录名使用北京时间。请将含语音、图形和图表信息的目录留在本地。录制不会操作账户、扫描桌面、监听全局按键或转写语音。

从 1.2.2 起，面板计时暂停时冻结，和日志中的 `activeMs` 一致。离线查看仍用包含暂停时长的 `ms`，以便对齐实际时间和分段录音。暂停期间在同一张图上平移、缩放、修改画线、操作模拟单或推进复盘都会实际生效。续录检查点保留当时能读取到的结果，不补写中间的动作，也不会撤销修改。

### 录制目录

从 1.2.1 版开始，每次开始新录制时按以下顺序选择路径。暂停后继续沿用当前会话目录。

1. 单张图表在「训练录制 → 录制目录」填写的完整目录优先。
2. 留空时读取当前 Windows 用户的 `%LOCALAPPDATA%\AtasTrainingReplay\RecordingDirectory.txt`。该文件仅填一行完整目录，例如 `E:\CodexProject\AtasTrainingReplay\Sessions`，不加引号。修改后从下一次新录制生效。
3. 上述文件不存在或内容为空时，使用 `%LOCALAPPDATA%\AtasTrainingReplay\Sessions`。如果已指定目录但写入失败，录制会报错并停止，避免回退到其他盘。

改动路径不会搬迁旧录制、模拟计划、进度或插件备份。查旧录制时可直接指定原会话文件夹。

- **事件**保存在 `events.jsonl`。同一会话的 `seq` 为顺序号，`ms` 是从开始录制起经过的毫秒数，包含暂停时间。每次回退或续录都会递增 `segment`。行情和对象时间以 UTC 保存，面板、导出和离线图片用北京时间。十字线指向的 K 线开盘时间与当时已揭示行情的截止时间分开保存。
- **状态**按变化追加。鼠标移动限频约 30 次/秒，绘图对象通常每 250 毫秒检查一次，指标列表约每 3 秒更新。完整检查点默认每 120 秒一次，开始、回退、暂停、续录和手动结束时也会采集。用 `comparison` 记录与上次观测的差异，再以新检查点纠偏。差异可能来自正常操作。两次观察之间就完成并撤销的操作可能看不到，丢失的瞬间不会自动恢复。
- **行情**保存在 `bars`，每行最多 32 根已揭示的可见 K 线。每根含索引、开盘时间、开高低收、成交量。默认还含各价位的价格、Bid、Ask 和总成交量。每个会话按开盘时间去重，平移、回退、续录后只补缺少的 K 线。数据来自当前图表，不另发历史请求。关闭「保存已揭示的足迹」可减小体积，但离线重建会缺少价位明细。快速平移时可能有 K 线来不及采集。
- **图形**包括矩形、趋势线、水平线和射线、竖线、横纵高亮、斐波那契回撤、部分文字和原生模拟头寸。斐波那契保存 12 档及反向、延伸和显示设置。暂不还原自由画笔。记录指标名称、别名、显隐、所在面板和版本，离线读取无需这些指标。不会保存它们的全部配置或计算结果。
- **参考图**默认每 60 秒尝试保留一张主图，开始和续录时也会请求。将「主图留图」设为 0 可关闭录制留图。1.3.0 在已安装窗口组件的 ATAS 图表上优先取合成后的主图，`frame.data.source` 为 `window_crop`。没有组件时仍会尝试 `skia_pixels` 或 `command_preview`，后两种可能缺少较晚绘制的图层。关闭录制后可检查 `summary.json` 中的 `frames` 与 `frameErrors`。在 `events.jsonl` 查 `frame`、`frame_error`、`frame_skipped` 可定位到对应片段和文件。
- **录音**使用 `mic-*.wav`，单声道 16 kHz、16 位 PCM，每分钟约 1.92 MB。可用 `audio_start` 与 `session` 的 `stopwatchTicks` 之差除以 `stopwatchFrequency` 对齐，再用 `audio_progress` 和实际样本数核对。关闭时后台写完队列，`summary.json` 的 `completed` 表示日志正常结束，参考图、语音等是否有缺失需同时看事件中的错误和警告。

## 按录制时间回看

从仓库根目录运行下面的命令。示例取默认目录下最近一次会话的第 35.5 秒，可改用毫秒数 `35500` 或 `end`。这里的时间是录制用时，与图表行情时间独立。工具只读取本地日志，无需打开 ATAS 或安装第二个指标。

```powershell
$homeDir = Join-Path $env:LOCALAPPDATA 'AtasTrainingReplay'
$settingsFile = Join-Path $homeDir 'RecordingDirectory.txt'
$root = if (Test-Path -LiteralPath $settingsFile) { ([string](Get-Content -Raw -LiteralPath $settingsFile)).Trim() }
if (!$root) { $root = Join-Path $homeDir 'Sessions' }
$root = [Environment]::ExpandEnvironmentVariables($root)
$session = Get-ChildItem -LiteralPath $root -Directory |
    Sort-Object Name -Descending | Select-Object -First 1
if (!$session) { throw '这个目录还没有录制会话。' }
dotnet run --project tools/training_review -c Release -- $session.FullName 00:00:35.500
```

输出位于该会话内的 `review` 子目录，每次新建一个文件夹。命令末尾也可指定另一个空的输出目录。`state.json` 列出请求时间、实际最近事件、视口、模拟计划、图形、参考图位置、录音片段与估算偏移、缺失数据等信息。`reconstruction.png` 按已记录的数据还原主图，风格和第三方图层以当时的参考图为准。工具不读取请求时间之后的行情来补图。遇到暂停或事件断档且尚未取得新检查点，只输出带状态标记的 JSON。第一次检查点前没有可还原的画面。

### 复盘单笔模拟计划

从 1.5.0 起，默认按录制时的显示状态还原，旧会话缺省为显示。分析一笔交易时，在会话路径前加 `--hide-plans` 生成没有计划的行情图。查看新目录里 `state.json` 的 `state.plans`，按方向、锚点、入场价和操作记录核对完整 ID。用 `--plan` 只叠加那一笔，找不到唯一匹配时会报错。旧会话也能使用这两个选项。

```powershell
$at = '00:18:33.500'
$out = Join-Path 'E:\CodexProject\Outputs\AtasTrainingReplay\Review' ([guid]::NewGuid().ToString('N'))
dotnet run --project tools/training_review -c Release -- --hide-plans $session.FullName $at $out
if ($LASTEXITCODE -ne 0) { throw '请检查会话与录制时刻。' }
$state = Get-Content -Raw -LiteralPath (Join-Path $out 'state.json') | ConvertFrom-Json
$state.state.plans | Select-Object id,isLong,leftUtc,entryPrice,stopPrice,targetPrice
$id = '替换成目标计划的完整 ID'
dotnet run --project tools/training_review -c Release -- --plan $id $session.FullName $at "$out-single"
```

筛选只改变生成图。`planOverlay` 记录筛选方式和计划数量，`state.plans` 仍保留全部计划。原始参考图中已经显示的图形无法通过这些参数消除。

## 用专用 ATAS 图重新截图

从 1.3.0 起，旧录制也可使用。保持图表展开，品种、周期、合约和交易时段应与录制一致。默认只使用已加载的历史。要看大单色块，请保留当时的足迹模板、Big Trades 参数及所需历史数据。建议用独立的未联动图窗，避免其他图表跟随滚动。

1. 在这张图添加 **Training Replay · 手动复盘**。在「复盘截图 → 本机截图通道」填 `GC5-TEST` 或一个唯一的短名称。留空关闭。只给专用图填写，不要把已启用的设置复制到所有图。无需点击开始或录制。
2. 保持该图为窗口当前标签页，并让图表至少露出一部分。ATAS 在窗口完全被遮挡时可能停止重绘。插件会重试重绘，未等到新画面时返回错误。不要最小化、完全移出屏幕或切换图表。Windows 可能短暂显示窗口捕获边框。不要在定位时拖动、缩放或关闭图表。
3. agent 在本机指定会话与**录制经过时间**，使用包含暂停时间的 `ms` 或 `hh:mm:ss.fff`。同一 Windows 用户下的进程可以向已开启的通道请求定位和主图。工具不接收账户、窗口句柄或键鼠指令。默认离线模式不会连接 ATAS。

使用上文已选定的 `$session`，在仓库根目录执行。请核对通道名和录制时刻，每次使用新输出目录。

```powershell
$tool = (Resolve-Path 'tools/training_review/bin/Release/net10.0-windows/TrainingReview.dll').Path
$s = $session.FullName
$at = '00:17:45.000'
$out = Join-Path 'E:\CodexProject\Outputs\AtasTrainingReplay\Review' ([guid]::NewGuid().ToString('N'))
dotnet $tool --atas GC5-TEST $s $at $out
if ($LASTEXITCODE -ne 0) { throw '重新截图失败，请检查通道状态、历史范围及窗口是否可见。' }
```

- `state.json` 和 `reconstruction.png` 仍由离线工具生成。原始参考图在会话目录中，查 `lastFrame` 的文件名、时间与片段。看不到当时原图时请明确标记缺失。切勿用较晚的帧推测当时已显示的内容。
- `atas-recapture.png` 是当前 ATAS 重画后的主图，使用**现在**的原生画线、指标和数据。右侧未来行情会再次遮挡。随后只在图片副本上叠加旧模拟单与橙色指针位置。不会把旧画线、计划或鼠标动作写回 ATAS。旧画线可对照离线图。新截图不能证明原来屏幕上有哪些大单、遮挡或使用了哪些过滤参数。当前指标可能已用后续行情重算。
- 同样可以用 `dotnet $tool --atas GC5-TEST --hide-plans $s $at $out` 或 `dotnet $tool --atas GC5-TEST --plan $id $s $at $out`，各用一个新目录。专用图打开「隐藏计划」时会省略默认叠加，明确指定单笔时可在图片副本显示该笔。核对 `atas-recapture.json` 中的 `result.plansSuppressed` 和 `result.projectedPlans`。原生图形与其他指标仍按专用图当前设置显示。
- 从 1.3.1 起，插件先切换到录制中的图表模式，再恢复缩放和位置。对于足迹图（`Clusters`），还会应用录制中的足迹内容、样式和配色。模式不符时终止请求，避免把普通 K 线当作足迹图保存。请求结束后尝试还原专用图原来的模式、足迹设置、缩放与位置。
- `atas-recapture.json` 标明 `original=false`，包含请求时点、历史视口、真实返回的视口、截图来源与指标清单。比较 `position` 和 `result` 中的 `mode`、`footprintVisual`、`footprintContent`、`footprintColors` 并检查 `result.warnings`。模板、显示尺寸和柱间距有差异时优先对齐 K 线中心。
- 录制中或暂停录制时拒绝定位。时间、截止 K 线、合约价格或根数不符时拒绝返回。Windows 窗口捕获只绑定图表所属窗口，仅把主图矩形从显存读回。图窗尺寸变化、时间过期、画面标记不匹配或黑屏时不会改截桌面，也不会使用上一帧。主图内显示的文字和账户标注可能入图，请自行关闭敏感图层。

### 专用图按录制切换历史（1.6.0 起）

只有需要自动切换日期时，在独立、未联动、无策略的图上同时填通道名和勾选「复盘截图 → 专用截图图表（允许切换日期）」。该图停用训练面板，不读取或写入模拟训练存档。这个开关让同一 Windows 用户的本机进程可重载这张图的历史，请勿在看盘图或练习图启用。ATAS 更改区间可能停止图上的策略，所以插件检查策略和联动状态，发现策略、联动或正在录制时拒绝重载。

1.6.1 起，「通道状态」区分「仅截图」和「专用图 · 可切日期」。切换历史后，指标在计算结束时尝试建立专用通道，新旧实例短暂重叠时会等待释放通道。浮窗被其他窗口完全遮住时，仍可能正常加载历史和重连。重新截图还要等 ATAS 画出目标时刻的新画面。让专用图在浮窗内保持选中，露出部分图表直到截图返回即可，无需一直置顶。若日期和首尾 K 线已对上，截图却提示“未完成首次绘制”或“ATAS 未重绘复盘图”，先检查可见性，再用新输出目录重截。无需重复加载日期。

接上文的 PowerShell 示例，按需运行下面的命令。`--range-status` 只读，`--load-range` 用 ATAS 日期框的首尾日期。一般重截只需最后两行。多个请求请串行发送。

```powershell
$channel = 'GC5-TEST'
dotnet $tool --atas $channel --range-status
dotnet $tool --atas $channel --load-range 2025-09-29 2025-10-06
$out = Join-Path 'E:\CodexProject\Outputs\AtasTrainingReplay\Review' ([guid]::NewGuid().ToString('N'))
dotnet $tool --atas $channel --auto-range --hide-plans $s $at $out
```

`--auto-range` 可搭配 `--plan $id`。优先使用录制里的 `chart.trainingDates`。没有日期信息的旧录制先检查可见区间是否已覆盖，不够时按视口首日向前 3 天、截止日向后 1 天补取，末日最多为今天。命令等待相同图表返回稳定的首尾 K 线及根数，然后检查时点、锚点及价格。若未能确认结果，先查 `--range-status`，避免反复重载。日期切换后保留最后一次加载的范围，截图结束只还原该范围内的视口及显示模式。检查 `atas-recapture.json` 的 `loaded` 字段核实实际历史。

## 构建与检查

从仓库根目录执行。项目默认读取 `D:\ATAS Platform` 下的本机 SDK。离屏测试使用模拟行情，不操作正在运行的 ATAS。

```powershell
dotnet build atas_training_replay/AtasTrainingReplay.csproj -c Release
dotnet build tools/training_review/TrainingReview.csproj -c Release
.\tools\training_capture\build.cmd
dotnet run --project tests/training_replay_smoke/TrainingReplaySmoke.csproj -c Release
dotnet run --project tests/training_replay_sdk/TrainingReplaySdk.csproj -c Release
dotnet run --project tests/training_replay_checkpoint -c Release -- --record
dotnet run --project tests/training_replay_checkpoint -c Release -- --native
dotnet run --project tests/training_replay_checkpoint -c Release -- --frames
$tool = (Resolve-Path 'tools/training_review/bin/Release/net10.0-windows/TrainingReview.dll').Path
$testRoot = Join-Path 'E:\CodexProject\Outputs\AtasTrainingReplay\Tests' ([guid]::NewGuid().ToString('N'))
dotnet run --project tests/training_replay_checkpoint -c Release -- --ranges $tool $testRoot
```

窗口组件使用 Visual Studio 2022 C++ x64 工具链、Windows SDK 和 Windows Graphics Capture。将 `tools\training_capture\bin\AtasChartFrame.exe` 安装到 `%LOCALAPPDATA%\AtasTrainingReplay\Capture\1.3.0\`。插件按需启动一次性进程，窗口与裁剪范围由当前图表计算，采集进程不单独保存文件。只在 ATAS 指标目录放 `AtasTrainingReplay.dll`。

部署文件为 `atas_training_replay\bin\Release\net10.0-windows\AtasTrainingReplay.dll`，安装目录为 `%APPDATA%\ATAS\Indicators`。这个 DLL 独立运行。离屏录制测试使用本机已有的 2025-10-01 GC 逐笔样本，只读。录音测试使用合成数据，不开启麦克风。

## 从导出文件恢复计划

`tools/training_replay_restore` 是一次性合并工具，支持单一品种、时间周期、UTC+8、收盘决策且后移为 1 的 CSV。它使用计划原始价位，盈亏由回放重新计算。先用以下命令预览，把路径、训练组和预期行数换成实际值。确认后在命令末尾追加 `--apply` 才会写入。写入时请暂停编辑该训练组，之后重新加载指标。

```powershell
dotnet run --project tools/training_replay_restore/TrainingReplayRestore.csproj -c Release -- 'D:\Training\training.csv' "$env:LOCALAPPDATA\AtasTrainingReplay" 1 53
```

工具会保留现有进度和计划。已导入过的 ID 会跳过，包含曾导入后主动删除的计划。现有存档的备份保存在记录目录的 `Backups` 子目录中。
