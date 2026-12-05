CD-ALNS v2-frozen Windows x64 服务器包

解压完整 ZIP。安装 .NET 8 Runtime x64，并使用可运行 Gurobi 10.0.1 的本机授权。每场求解由启动器在独立工作目录生成 gurobi.env。

  powershell -NoProfile -File .\Run.ps1 -Action Plan
  powershell -NoProfile -File .\Run.ps1 -Action Preflight
  powershell -NoProfile -File .\Run.ps1 -Action Batch1
  powershell -NoProfile -File .\Run.ps1 -Action Batch2
  powershell -NoProfile -File .\Run.ps1 -Action Bounds -Case SMALL
  powershell -NoProfile -File .\Run.ps1 -Action Single -Case SMALL -Method mip -TotalSeconds 180
  powershell -NoProfile -File .\Run.ps1 -Action Single -Case JZ -Method alns -EndpointOccupationSeconds 120
  powershell -NoProfile -File .\Run.ps1 -Action Status

Main 运行原三种方法、三个算例的九组主实验。Batch1 同时运行三个算例的上包络顺序式基线。Batch2/Ablation 运行 JH 的六个种子（0–5），每个种子包含 guided / no-quota / no-retiming / random-train，并运行 JZ 的 300 秒端点占道敏感性。主实验端点默认 0 秒。Single 可选择方法、种子、端点时长或 ALNS 变体，control 保留原等规模配额对照。

Bounds 支持闭式解析证书、分阶段宏—微加强界以及 Direct MILP 的 comparison_span_bound 和 exact_span_bound；其中 Direct 只在预算足够时完成两个下界阶段。下界报告保留原生状态与作用范围。保留 .pdb 支持不依赖工作区的 Portable PDB 自检。

每场求解保存原生退出码、调度参数和原始结果。有严格联合快照时自动用 bin_validation 的独立 CLI 复核并核对 SHA-256。只有验证通过才记录 Accepted。MicroInfeasible、预算内无解、异常退出各自留存。-Workers 指定同批并行进程槽数，默认 1，-Threads 指定原生线程数（ALNS 固定 4）。重新执行会跳过同包已核验的任务，其余以新 attempt 保存。

数据目录与原服务器包 51 个文件逐项一致。波次分析按原冻结数据目录和参数另行运行；本包固定批次使用原服务器包三套全线数据。source_identity.json 与 package_manifest.json 含源码和包文件 SHA-256。
