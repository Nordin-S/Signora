// Hangfire is registered here once the database exists (#5). Until then the
// worker is a bare generic host: it starts, logs its lifetime and stops on SIGTERM.
var builder = Host.CreateApplicationBuilder(args);

var host = builder.Build();
host.Run();
