// Sets the file's version resource — what Explorer's Properties dialog and Task
// Manager's Details-tab Publisher column show. This is plain metadata, not a
// signature: it does not affect the UAC or SmartScreen "Unknown Publisher"
// warnings, which are driven by Authenticode code signing instead.
using System.Reflection;

[assembly: AssemblyTitle("Legion Vitals")]
[assembly: AssemblyDescription("Live hardware telemetry for the Legion 5")]
[assembly: AssemblyCompany("abiram")]
[assembly: AssemblyProduct("Legion Vitals")]
[assembly: AssemblyCopyright("Copyright 2026 abiram")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]
