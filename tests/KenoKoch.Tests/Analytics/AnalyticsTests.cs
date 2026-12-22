using KenoKoch.BuildingBlocks.Persistence;
using KenoKoch.Modules.Analytics.Activity;
using KenoKoch.Modules.Analytics.Components;
using KenoKoch.Modules.Analytics.Persistence;
using KenoKoch.Modules.Analytics.Presence;
using KenoKoch.Modules.Analytics.Stats;
using KenoKoch.Modules.Analytics.Tracking;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace KenoKoch.Tests.Analytics;

public sealed class PageViewMiddlewareTests
{
    private static HttpContext Request(string path, string userAgent = "Mozilla/5.0 Edg/141.0", string? fetchDest = "document", int status = 200, string contentType = "text/html; charset=utf-8")
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = path;
        context.Request.Headers.UserAgent = userAgent;
        if (fetchDest is not null)
        {
            context.Request.Headers["Sec-Fetch-Dest"] = fetchDest;
        }

        context.Response.StatusCode = status;
        context.Response.ContentType = contentType;
        return context;
    }

    [Fact]
    public void Browser_document_requests_are_counted() =>
        Assert.True(PageViewMiddleware.ShouldCount(Request("/demos")));

    [Fact]
    public void Enhanced_navigation_requests_are_counted()
    {
        var context = Request("/architektur", fetchDest: "empty");
        context.Request.Headers.Accept = "text/html; blazor-enhanced-nav=on";

        Assert.True(PageViewMiddleware.ShouldCount(context));
    }

    [Theory]
    [InlineData("Mozilla/5.0 (compatible; Googlebot/2.1)")]
    [InlineData("AlwaysOn")]
    [InlineData("curl/8.4.0")]
    public void Bots_and_probes_are_ignored(string userAgent) =>
        Assert.False(PageViewMiddleware.ShouldCount(Request("/", userAgent)));

    [Fact]
    public void Requests_without_fetch_metadata_are_ignored() =>
        Assert.False(PageViewMiddleware.ShouldCount(Request("/", fetchDest: null)));

    [Fact]
    public void Errors_and_assets_are_ignored()
    {
        Assert.False(PageViewMiddleware.ShouldCount(Request("/gibts-nicht", status: 404)));
        Assert.False(PageViewMiddleware.ShouldCount(Request("/css/app.css", contentType: "text/css")));
    }

    [Theory]
    [InlineData("/", "/")]
    [InlineData("/Demos/", "/demos")]
    [InlineData("/architektur", "/architektur")]
    public void Paths_are_normalized(string path, string expected) =>
        Assert.Equal(expected, PageViewMiddleware.NormalizePath(path));
}

public sealed class MetricsBufferTests
{
    [Fact]
    public void Increments_are_aggregated_and_drained_once()
    {
        var buffer = new MetricsBuffer(TimeProvider.System);
        buffer.Increment(MetricNames.Page("/"));
        buffer.Increment(MetricNames.Page("/"));
        buffer.Increment(MetricNames.PlcStarted);

        var drained = buffer.Drain();

        Assert.Equal(2, drained.Count);
        Assert.Equal(2, drained.Single(d => d.Key.Metric == "page:/").Value);
        Assert.Empty(buffer.Drain());
    }

    [Fact]
    public void Restored_values_are_kept_for_the_next_flush()
    {
        var buffer = new MetricsBuffer(TimeProvider.System);
        buffer.Increment(MetricNames.GuestbookEntry, 3);
        var drained = buffer.Drain();

        buffer.Restore(drained);
        buffer.Increment(MetricNames.GuestbookEntry);

        Assert.Equal(4, Assert.Single(buffer.Drain()).Value);
    }
}

public sealed class ActivityFeedTests
{
    [Fact]
    public void Feed_keeps_newest_items_first_and_notifies_subscribers()
    {
        using var feed = new ActivityFeed(TimeProvider.System);
        ActivityItem? received = null;
        feed.Added += item => received = item;

        feed.Add(ActivityKind.Plc, "cpu", "erstes");
        feed.Add(ActivityKind.Guestbook, "message", "zweites");

        Assert.Equal("zweites", feed.Items[0].Text);
        Assert.Equal("zweites", received?.Text);
    }

    [Fact]
    public void Feed_is_capped()
    {
        using var feed = new ActivityFeed(TimeProvider.System);
        for (var i = 0; i < 50; i++)
        {
            feed.Add(ActivityKind.Plc, "cpu", $"#{i}");
        }

        Assert.Equal(30, feed.Items.Count);
    }

    [Fact]
    public void Only_allowed_reactions_are_broadcast()
    {
        using var feed = new ActivityFeed(TimeProvider.System);

        Assert.True(feed.TryReact("🚀"));
        Assert.False(feed.TryReact("<script>"));
        Assert.Single(feed.Items);
    }
}

public sealed class LiveStatsStripTests
{
    [Fact]
    public async Task Leaving_the_page_while_statistics_are_loading_does_not_break_the_circuit()
    {
        var database = new DatabaseState();
        database.Set(DatabaseStatus.Ready);
        var dbFactory = new PendingDbContextFactory();
        await using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(TimeProvider.System)
            .AddSingleton(database)
            .AddSingleton<PresenceTracker>()
            .AddSingleton<MetricsBuffer>()
            .AddSingleton<IDbContextFactory<AnalyticsDbContext>>(dbFactory)
            .AddSingleton<StatsService>()
            .BuildServiceProvider();
        await using var renderer = new InteractiveTestRenderer(services);

        var rendering = await renderer.StartAsync<LiveStatsStrip>();
        await dbFactory.Requested.WaitAsync(TimeSpan.FromSeconds(10));
        await renderer.RemoveAsync();
        dbFactory.Fail();
        await rendering.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Empty(renderer.Exceptions);
    }

    /// <summary>Simuliert eine pausierte Serverless-Datenbank: Die Abfrage hängt, bis der Test sie beendet.</summary>
    private sealed class PendingDbContextFactory : IDbContextFactory<AnalyticsDbContext>
    {
        private readonly TaskCompletionSource _requested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<AnalyticsDbContext> _pending = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Requested => _requested.Task;

        public void Fail() => _pending.SetException(new TimeoutException());

        public AnalyticsDbContext CreateDbContext() => throw new NotSupportedException();

        public Task<AnalyticsDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            _requested.TrySetResult();
            return _pending.Task;
        }
    }

#pragma warning disable BL0006 // Minimaler Renderer: sammelt unbehandelte Ausnahmen, die sonst den Circuit beenden.
    private sealed class InteractiveTestRenderer(IServiceProvider services) : Renderer(services, NullLoggerFactory.Instance)
    {
        private int _componentId;

        public List<Exception> Exceptions { get; } = [];

        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

        protected override RendererInfo RendererInfo { get; } = new("Test", isInteractive: true);

        /// <summary>Startet das Rendern; der innere Task endet erst, wenn alle asynchronen Arbeiten fertig sind.</summary>
        public async Task<Task> StartAsync<TComponent>()
            where TComponent : IComponent
        {
            Task rendering = Task.CompletedTask;
            await Dispatcher.InvokeAsync(() =>
            {
                _componentId = AssignRootComponentId(InstantiateComponent(typeof(TComponent)));
                rendering = RenderRootComponentAsync(_componentId);
            });
            return rendering;
        }

        public Task RemoveAsync() => Dispatcher.InvokeAsync(() => RemoveRootComponent(_componentId));

        protected override void HandleException(Exception exception) => Exceptions.Add(exception);

        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;
    }
#pragma warning restore BL0006
}
