using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Bedrock;
using Metronome;
using Slate.Data;

namespace Slate;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers Slate and its reminder job (<c>slate:reminders</c>, every minute, on Metronome). Requires Bedrock, Mesh and Signal (for reminders).
    /// Storage defaults to in-memory; add <see cref="AddSlateBedrockData"/> for durable bookings.
    /// </summary>
    public static IServiceCollection AddSlate(this IServiceCollection services, Action<SlateOptions>? configure = null)
    {
        var o = services.AddOptions<SlateOptions>();
        if (configure is not null) o.Configure(configure);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<SlateOptions>, SlateOptionsValidator>());
        services.AddOptionsWithValidateOnStart<SlateOptions>();

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ISlateStore, InMemorySlateStore>();
        services.TryAddSingleton<ISlate, SlateService>();
        services.TryAddSingleton<ReminderService>();
        services.AddScheduledJob("slate:reminders", "* * * * *", async (ctx, ct) => await ctx.Services.GetRequiredService<ReminderService>().SendDueAsync(ct));
        return services;
    }

    public static IServiceCollection AddSlateBedrockData(this IServiceCollection services)
    {
        services.AddBedrockDbContext<SlateDb>();
        services.TryAddSingleton<ISlateDbFactory, BedrockSlateDbFactory>();
        services.RemoveAll<ISlateStore>();
        services.AddSingleton<ISlateStore, EfSlateStore>();
        return services;
    }

    /// <summary>Registers a cancellation policy. A resource selects it by <see cref="Resource.PolicyName"/>; one named <c>default</c> replaces the built-in default.</summary>
    public static IServiceCollection AddSlateCancellationPolicy(this IServiceCollection services, ICancellationPolicy policy) => services.AddSingleton(policy);

    public static IServiceCollection AddSlateNoShowPolicy(this IServiceCollection services, INoShowPolicy policy) => services.AddSingleton(policy);
}
