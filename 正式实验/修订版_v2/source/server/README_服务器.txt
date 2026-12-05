CD-ALNS v2.1-frozen Windows x64 服务器运行包

解压完整 ZIP，在解压目录使用 64 位 Windows PowerShell 4.0 或更新版本。安装 .NET 8 Runtime x64，配置可运行 Gurobi 10.0.1 的本机授权。

  powershell -NoProfile -File .\Run.ps1 -Action Plan
  powershell -NoProfile -File .\Run.ps1 -Action Preflight -Threads 4
  powershell -NoProfile -File .\Run.ps1 -Action All -Threads 4 -Workers 2
  powershell -NoProfile -File .\Run.ps1 -Action Waves -Case JZ
  powershell -NoProfile -File .\Run.ps1 -Action Bounds -Case SMALL
  powershell -NoProfile -File .\Run.ps1 -Action Single -Case JZ -Method alns -TotalSeconds 21600
  powershell -NoProfile -File .\Run.ps1 -Action Single -Case SMALL -Method alns -RepairMode shallow -Threads 2 -TotalSeconds 120
  powershell -NoProfile -File .\Run.ps1 -Action Single -Case SMALL -Method mip -SpanCapSeconds 13000 -Threads 2 -TotalSeconds 120
  powershell -NoProfile -File .\Run.ps1 -Action Status

All 依次运行 Batch1、Waves、Sensitivity、Batch2。各队列可单独运行。

- Batch1 按四种方法比较 SMALL（3600 秒）、JZ（10800 秒）及 JH（21600 秒）。主比较端点占道为 0 秒。
- Waves 按两种方法 ALNS、MIP 运行 12 个波次。JZ 波次用 1800 秒，JH 波次用 3600 秒。
- Sensitivity 用 3000 秒运行 JZ 三档车站停站配额和三个跨度上限（33000、41000、50000 秒）。跨度上限用于约束直接 MIP，严格复核保存的跨度和快照，审计见 sp_strict_audit.json。
- Batch2 运行 JH 的 full、shallow、neutral 各六种子（21600 秒），以及 JZ 的 guided、no-quota、no-retiming、random-train 各六种子和 120、300 秒端点占道（3600 秒）。
- Bounds 运行闭式解析证书、分阶段宏–微加强界及直接 MIP。下界文件保留原生状态及适用范围。
- Single 接受一个数据集 ID、方法、种子和总时限。ALNS 支持 -RepairMode full|shallow|neutral，或 -Variant control|no-quota|no-retiming|random-train。跨度上限仅用于 -Method mip。
- Main 保留原三方法队列，Ablation 等同 Batch2。Plan 和 Preflight 可加 -Queue 查看或预检指定队列，默认为 All。

-Threads 指定每场求解的线程预算，默认 4，可设 1–64。Windows 并发许可证预检在单一进程内启动同数量的单线程 Gurobi 环境，并报告可用物理内存与处理器数。-Workers 指定同时执行的求解进程槽数，默认 1。整线 JH 的直接 MIP 独占运行，等待其他本队列进程结束后才启动。

每次尝试保留参数、原生退出码、标准输出、错误日志和结果。发布的最终与首个严格联合快照均由 bin_validation 下的独立程序复核。Accepted 要求求解正常退出且独立验证通过，带跨度上限的结果还须通过对应审计。同一包中已经核验的终态会跳过，未完成或失败的作业以新 attempt 保存。

17 套标准化数据集和 289 个数据文件逐一与三个原压缩包的源流及清单核对 SHA-256。package_manifest.json 记录其来源和 SHA-256，source_identity.json 记录冻结提交和源码哈希。Portable PDB 内嵌参与编译的源码，可离线校验。
