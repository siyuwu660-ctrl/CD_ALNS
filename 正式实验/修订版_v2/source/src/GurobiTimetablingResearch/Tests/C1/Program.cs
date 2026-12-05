using C1Gates;
if (args.Length == 2 && args[0]=="count")
    GateCounts.Measure(args[1]);
else if (args.Length == 3 && args[0]=="fixtures")
    return GateChecks.CheckAll(args[1],args[2]) ? 0 : 2;
else
    throw new ArgumentException("Expected count <dataset> or fixtures <inputs> <evidence>.");
return 0;