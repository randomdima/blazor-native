using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace BlazorNative.Components;

/// <summary>The services Razor components in the engine expect from their renderer's container.</summary>
public static class UiComponentServices
{
    /// <summary>
    /// Adds what <see cref="DomRenderer"/>'s components need: an error boundary's logger (to the console), the window
    /// (<see cref="UiWindow"/>), and the <see cref="IJSRuntime"/> (<see cref="UiJSRuntime"/>), each one per container and so
    /// per renderer.
    /// </summary>
    public static IServiceCollection AddUiComponents(this IServiceCollection services)
        => services.AddSingleton<IErrorBoundaryLogger, ConsoleErrorBoundaryLogger>()
            .AddSingleton<UiWindow>()
            .AddSingleton<UiJSRuntime>()
            .AddSingleton<IJSRuntime>(static s => s.GetRequiredService<UiJSRuntime>());

    private sealed class ConsoleErrorBoundaryLogger : IErrorBoundaryLogger
    {
        public ValueTask LogErrorAsync(Exception exception)
        {
            Console.WriteLine($"razor: error boundary caught {exception.GetType().Name}: {exception.Message}");
            return ValueTask.CompletedTask;
        }
    }
}
