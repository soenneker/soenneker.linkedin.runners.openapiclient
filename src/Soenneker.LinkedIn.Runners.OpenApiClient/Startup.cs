using Soenneker.Utils.File.Registrars;
using Soenneker.Utils.Directory.Registrars;
using Microsoft.Extensions.DependencyInjection;
using Soenneker.Kiota.Util.Registrars;
using Soenneker.Managers.Runners.Registrars;
using Soenneker.OpenApi.Fixer.Registrars;
using Soenneker.LinkedIn.Runners.OpenApiClient.Utils;
using Soenneker.LinkedIn.Runners.OpenApiClient.Utils.Abstract;
using Soenneker.LinkedIn.Runners.OpenApiClient.Documentation;
using Soenneker.Playwrights.Installation.Registrars;
using Soenneker.Postman.Converter.Registrars;
using Soenneker.OpenApi.Merger.Registrars;

namespace Soenneker.LinkedIn.Runners.OpenApiClient;

/// <summary>
/// Console type startup
/// </summary>
public static class Startup
{
    // This method gets called by the runtime. Use this method to add services to the container.
    public static void ConfigureServices(IServiceCollection services)
    {
        services.SetupIoC();
    }

    public static IServiceCollection SetupIoC(this IServiceCollection services)
    {
        services.AddHostedService<ConsoleHostedService>()
                .AddFileUtilAsSingleton()
                .AddDirectoryUtilAsSingleton()
                .AddSingleton<IFileOperationsUtil, FileOperationsUtil>()
                .AddSingleton<ILearnDocumentationSource, LearnDocumentationSource>()
                .AddSingleton<IPostmanSpecSource, PostmanSpecSource>()
                .AddSingleton<IDocumentationSpecGenerator, DocumentationSpecGenerator>()
                .AddPostmanConverterAsSingleton()
                .AddOpenApiMergerAsSingleton()
                .AddPlaywrightInstallationUtilAsSingleton()
                .AddRunnersManagerAsSingleton()
                .AddOpenApiFixerAsSingleton()
                .AddKiotaUtilAsSingleton();

        return services;
    }
}
