using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Piggyback.Extension;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
// One screen, so no router: the page address inside an extension is /index.html.
builder.RootComponents.Add<Dashboard>("#app");
await builder.Build().RunAsync();
