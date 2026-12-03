using BlazorNative.Components;
using Counter.Components;

// counter: a template-shaped app. Its startup is the Web App template's native one (Hosting-Model-Plan.md HM2); started by
// the shell, the same startup makes it a view of the shell's page instead of a window (UiViewConnection, Mirror-Plan.md N6).
BlazorNativeHostBuilder builder = BlazorNativeHostBuilder.CreateDefault(args);
builder.RootComponents.AddDocument<App>();
return builder.Build().Run();
