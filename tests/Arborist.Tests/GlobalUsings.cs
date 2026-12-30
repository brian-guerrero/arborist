global using Microsoft.VisualStudio.TestTools.UnitTesting;

// Test classes run in parallel, each on its own thread; classes that touch process-wide state
// (the environment, the console, the UI thread) opt out with [DoNotParallelize].
[assembly: Parallelize(Workers = 0, Scope = ExecutionScope.ClassLevel)]
