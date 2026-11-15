using Signora.Api;

var builder = WebApplication.CreateBuilder(args);
builder.AddSignoraApi();

var app = builder.Build();
app.UseSignoraApi();

app.Run();
