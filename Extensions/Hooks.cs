using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Amazon.S3;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

// What a hook sees of the controller that fired it. s3Client is null when the controller
// was built without S3.
public interface IHookContext
{
    DbContext ctx { get; }
    IAmazonS3 s3Client { get; }
    HttpContext HttpContext { get; }
}

// Global lifecycle hooks. A hook registered for T fires for every item that is a T, so one
// hook on an interface covers every entity implementing it.
public static class Hooks
{
    static readonly List<Action<object, IHookContext>> getItem = new();
    static readonly List<Action<object, IHookContext>> getPage = new();
    static readonly List<Action<object, IHookContext>> create = new();
    static readonly List<Action<object, IHookContext>> update = new();
    static readonly List<Action<object, IHookContext>> delete = new();
    static readonly List<Action<object, IHookContext>> logicalDelete = new();
    static readonly List<Action<Exception, IHookContext>> error = new();
    static readonly List<(Type Entity, Func<IHookContext, bool> Allow)> cacheRead = new();

    static readonly List<Func<object, IHookContext, Task>> createAsync = new();
    static readonly List<Func<object, IHookContext, Task>> updateAsync = new();
    static readonly List<Func<object, IHookContext, Task>> deleteAsync = new();

    // ── Runners ──
    public static void RunGetItem(object item, IHookContext context) => Run(getItem, item, context);
    public static void RunGetPage<E>(List<E> page, IHookContext context) => Run(getPage, page, context);
    public static void RunCreate(object item, IHookContext context) => Run(create, item, context);
    public static void RunUpdate(object item, IHookContext context) => Run(update, item, context);
    public static void RunDelete(object item, IHookContext context) => Run(delete, item, context);
    public static void RunLogicalDelete(object item, IHookContext context) => Run(logicalDelete, item, context);
    public static void RunError(Exception exception, IHookContext context) => error.ForEach(x => x(exception, context));

    // Caching is opt-in: with no hook for E, or none that allows this request, reads are never cached.
    public static bool CanCacheRead<E>(IHookContext context)
        => cacheRead.Any(h => h.Entity.IsAssignableFrom(typeof(E)) && h.Allow(context));

    public static Task RunCreateAsync(object item, IHookContext context) => RunAsync(createAsync, item, context);
    public static Task RunUpdateAsync(object item, IHookContext context) => RunAsync(updateAsync, item, context);
    public static Task RunDeleteAsync(object item, IHookContext context) => RunAsync(deleteAsync, item, context);

    static void Run(List<Action<object, IHookContext>> hooks, object item, IHookContext context)
    {
        foreach (var hook in hooks)
            hook(item, context);
    }

    static async Task RunAsync(List<Func<object, IHookContext, Task>> hooks, object item, IHookContext context)
    {
        foreach (var hook in hooks)
            await hook(item, context);
    }

    // ── Registration ──
    static void Add<T>(List<Action<object, IHookContext>> hooks, Action<T, IHookContext> hook)
        => hooks.Add((item, context) => { if (item is T typed) hook(typed, context); });

    static void AddAsync<T>(List<Func<object, IHookContext, Task>> hooks, Func<T, IHookContext, Task> hook)
        => hooks.Add((item, context) => item is T typed ? hook(typed, context) : Task.CompletedTask);

    public static void GetItem<T>(Action<T, IHookContext> hook) => Add(getItem, hook);
    public static void Create<T>(Action<T, IHookContext> hook) => Add(create, hook);
    public static void Update<T>(Action<T, IHookContext> hook) => Add(update, hook);
    public static void Delete<T>(Action<T, IHookContext> hook) => Add(delete, hook);
    public static void LogicalDelete<T>(Action<T, IHookContext> hook) => Add(logicalDelete, hook);

    // The page arrives as List<E>; IReadOnlyList is covariant, so a hook on T sees every page of an E that is a T.
    public static void GetPage<T>(Action<IReadOnlyList<T>, IHookContext> hook) => Add(getPage, hook);

    public static void GetItem(Action<object, IHookContext> hook) => GetItem<object>(hook);
    public static void GetPage(Action<IReadOnlyList<object>, IHookContext> hook) => GetPage<object>(hook);
    public static void Create(Action<object, IHookContext> hook) => Create<object>(hook);
    public static void Update(Action<object, IHookContext> hook) => Update<object>(hook);
    public static void Delete(Action<object, IHookContext> hook) => Delete<object>(hook);
    public static void LogicalDelete(Action<object, IHookContext> hook) => LogicalDelete<object>(hook);
    public static void Error(Action<Exception, IHookContext> hook) => error.Add(hook);

    // Allows GetItem/GetPage of entities that are a T to answer with Cache-Control, an ETag
    // and 304. The hook owns the Vary header, since it knows which request headers decide.
    public static void CacheRead<T>(Func<IHookContext, bool> allow) => cacheRead.Add((typeof(T), allow));

    public static void CreateAsync<T>(Func<T, IHookContext, Task> hook) => AddAsync(createAsync, hook);
    public static void UpdateAsync<T>(Func<T, IHookContext, Task> hook) => AddAsync(updateAsync, hook);
    public static void DeleteAsync<T>(Func<T, IHookContext, Task> hook) => AddAsync(deleteAsync, hook);

    // Runs every ECHooks registration in the entry assembly. Call once at startup.
    public static void Register()
    {
        var groups = Assembly.GetEntryAssembly()!.GetTypes()
            .Where(t => typeof(ECHooks).IsAssignableFrom(t) && t != typeof(ECHooks));

        // The registrations are static field initializers, which only run once the type is touched.
        foreach (var group in groups)
            RuntimeHelpers.RunClassConstructor(group.TypeHandle);

        ECHooks.RunAll();
    }
}

// Base for the consumer's hook files. A partial class cannot span assemblies, so the
// consumer declares one class deriving this, and each hook file is a partial of it that
// registers through a static field; adding a file is what adds its hooks:
//
//     public partial class AppHooks : ECHooks
//     {
//         static readonly bool _timestamps = Add(() => Hooks.Create<IModifiable>((x, _) => x.ModDate = DateTime.Now));
//     }
public abstract class ECHooks
{
    static readonly List<Action> registrations = new();

    protected static bool Add(Action registration)
    {
        registrations.Add(registration);
        return true;
    }

    internal static void RunAll() => registrations.ForEach(r => r());
}
