using Microsoft.AspNetCore.Components.WebAssembly.Hosting;

// The startup in a browser: Blazor's WebAssembly host.
partial class Program
{
    private static WebAssemblyHostBuilder CreateBuilder(string[] args) => WebAssemblyHostBuilder.CreateDefault(args);

    private static async Task<int> RunAsync(WebAssemblyHostBuilder builder, string[] args)
    {
        await builder.Build().RunAsync();
        return 0;
    }
}
