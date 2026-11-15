using Signora.Api;
using Signora.Api.Hosting;

var builder = WebApplication.CreateBuilder(OpenApiContract.BuilderOptions(args));
builder.AddSignoraApi();

var app = builder.Build();
app.UseSignoraApi();

app.Run();
