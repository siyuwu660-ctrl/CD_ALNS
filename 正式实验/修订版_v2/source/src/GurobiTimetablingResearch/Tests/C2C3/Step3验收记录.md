# Step 3 验收记录

比较基线为 `d020fe80bde8a6fbf60b87c570075c0e0f1ebe4b`。两个生产项目及独立 C2C3 测试工程均为 .NET 8 Release，均 0 警告、0 错误。主程序集使用 Gurobi 10.0.1。Portable PDB 自检匹配了 266 个编译文档，其中包含 C3 修改后的生产代码。主项目编译文档中 Tests 路径为 0 项。运行证据位于修订版的 `artifacts/step3`。

## C2 区间时分与 Small 实测

| 合成运行时分 | 主模型与局部修复 | 独立验收器 |
|---|---|---|
| 基准 130 秒加 7 秒，基准 120 秒加 6 秒 | 原生状态 2，可行 | 无违规 |
| 基准 130 秒加 8 秒 | 原生状态 3，不可行 | 1 条区间附加时分超限 |
| 基准 120 秒加 7 秒 | 原生状态 3，不可行 | 1 条区间附加时分超限 |

固定始发时刻 1,000 秒且启停附加、途中停站时间为 0 时，时间窗传播算得前后两段到达上限分别为 1,137 和 1,263 秒。独立测试核对两个整数上限，并在固定时刻之后调用 Gurobi 求解验证可行性。C2 生产取整逻辑无改动。

| Small 下界来源 | 报告下界（秒） | 状态 | 完成时刻（秒） |
|---|---:|---|---:|
| 闭式解析 StructuralSpanBoundRunner | 10,964.999999 | 解析证书完成，PDB 自检通过 | 0.245 |
| 独立宏观 ResourceGlobalSpanBoundSolver | 11,384.999999 | 原生 2，OPTIMAL，原生下界 11,385 | 1.445 |
| 宏微加强 StrengthenedSpanBoundRunner | 11,384.999999 | 最终层原生 2，OPTIMAL，5 站资源全部入模 | 59.029 |
| 整体 MILP 比较界 Direct comparison_span_bound | 11,264.999999 | 原生 9，TIME_LIMIT，有有限下界 | 8.875 |
| 整体 MILP 精确跨度界 Direct exact_span_bound | 11,384.999998999927 | 原生 2，OPTIMAL | 29.275 |

耗时为各入口开始起计，Direct 两行均取累计完成时刻。Direct 使用总预算 180 秒、预留 20 秒，实际经过 SolvingComparableSpanBound 和 Solving_global_span，53.463 秒内完成含原始快照回读的运行。加强下界使用总预算 240 秒，完成 6 阶段，最终 5 站模型共 90,511 行、13,262 个变量。程序另执行 `--bound-build-provenance`，其 PDB 和主程序集 SHA-256 与解析证书一致。同一次门禁验证五个有效报告下界均 ≤ 11,385 秒。

主程序集 SHA-256 为 `04BAD519D2BF1A874255C696EEF8C22152805E65F198C22B2AF199741491DD5D`，独立验收器为 `AE8C1F7E4178C7A38ECA4AE7AF98CF91B10C199B901379E57C731C2A47276B1E`。

## C3 配额扩张

| 用例 | 结果 |
|---|---|
| 1 下限紧 | 放开 1 个原停站后仅新增 1 个兼容替补。覆盖优先使用已选列车、固定窗口外访问不抵扣、固定停站通过移动时刻进入窗口。 |
| 2 上限紧 | 放开 1 个原通过访问后仅新增 1 个可取消停站。 |
| 3 上下限相等 | 从损失和增加两个方向开始，均只新增 1 个相反方向的补偿访问，未碰扩张上限。 |
| 4 共享访问与对照 | 同一访问补偿站配额与列车区段配额，仅新增 1 次。control=true 与 control=false 保留相同的种子、释放停站数、释放时刻数与列车数。另验证了无初始种子的亏额对照入口。 |
| 5 JZ 真实快照 | 同一快照、同一模型原始数据及同一批 71 个规则–种子组合。新旧版本均调用生产 Expand。 |

该 JZ 快照为 `JZ_alns_guided_seed0` 的只读副本，SHA-256 为 `273843ECBCE5054BF818EFD57DA47C6A3E865E57C80E3593399D79480BF2B279`。每条紧规则按列车编号和 StopId 选最多 4 个能触及紧边界的可变停站种子。样本为 67 个列车区段规则–种子组合、4 个站规则–种子组合，同一 StopId 跨不同规则可形成不同测试行。单次 Expand 使用默认上限。两版输入 SHA-256 相同，测量前后快照哈希一致。另以原生服务器包同规模对照自检通过。

| JZ 指标 | Step 2 基线 | Step 3 |
|---|---:|---:|
| 单次释放停站数，均值 / 最大 | 11.915 / 36 | 2.254 / 3 |
| 单次释放时刻访问数，均值 / 最大 | 11.915 / 36 | 2.254 / 3 |
| Bounded 次数和比例 | 18 / 71（25.35%） | 0 / 71（0%） |
| NeedsReplacement 为真 | 71 / 71 | 71 / 71 |

基线也执行了 C3-1，预期 2 个释放访问的断言复现失败，实际释放 7 个访问。新版全部 C3 回归通过。逐规则和种子原始计数见 `JZ配额扩张逐种子对照.csv`。

## 复现入口

先使用 `dotnet build -c Release` 编译两个生产项目，选 `--artifacts-path` 指向外部编译目录。主项目使用 `-r win-x64`，保留 Gurobi 原生 DLL 和 Portable PDB。再构建 `C2C3Gates.csproj`，向 MSBuild 传入 `-p:MainDllDir=<主程序 Release 目录>` 和 `-p:ValidationDllDir=<独立验收器 Release 目录>`。以下 gate 命令作为 `dotnet GurobiTimetablingResearch.Tests.dll` 的参数。每个输出路径使用新路径。

| 入口与参数 | 输出 |
|---|---|
| 主程序 `--structural-span-bound --dataset=<Small> --certificate-output=<结果根>/structural.json` | 解析下界和 Portable PDB 校验 |
| 主程序 `--strengthened-span-bound --dataset=<Small> --bound-output=<结果根>/strengthened --bound-total=240 --bound-threads=2` | 分阶段加强界 |
| 主程序 `--bound-build-provenance=<结果根>/strengthened-build-provenance.json` | 同次主程序 Portable PDB 校验 |
| 主程序 `--direct-joint-mip --dataset=<Small> --direct-output=<结果根>/direct --direct-total=180 --direct-reserve=20 --direct-threads=4` | 比较与精确跨度下界文件 |
| gate `macro <Small> <结果根>/macro-gurobi.log` | 将 stdout 保存为 `<结果根>/macro-stdout.log` |
| gate `runtime <Small> <新合成输入目录>` | 130 / 120 秒的四路径边界检查 |
| gate `quota` | 合成配额用例和对照 |
| gate `history <JZ> <历史快照副本>` | 用同一源码分别绑定基线、修订版主 DLL，stdout 分别保存为 `jz-baseline.jsonl` 和 `jz-step3.jsonl` |
| gate `history-compare <结果根>` 和 `bounds <结果根>` | 配额对照、Small 门禁和 PDB 证据复核 |
