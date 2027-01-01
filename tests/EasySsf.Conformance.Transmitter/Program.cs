using EasySsf.Conformance.Transmitter;

// by hand against a suite that runs locally: what the tests say for every module is said here
// once, and anything of it by an environment variable or an argument
CtsTransmitterApplication.Build(args, builder => builder.Configuration.Sources.Insert(0,
    new Microsoft.Extensions.Configuration.Memory.MemoryConfigurationSource { InitialData = CtsTransmitterApplication.StandaloneDefaults })).Run();
