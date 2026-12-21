using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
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

// A static method marked with one of these is a hook. Its parameters give the entity it fires
// for, its return type gives sync (void) or async (Task); Hooks.Register binds it at startup.
// It may sit in any class of the app, a shared partial or one of its own.
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public abstract class HookAttribute : Attribute { }

// The entity is the first parameter's type; a page hook takes IReadOnlyList<T>, which a List<E>
// satisfies for every E that is a T.
public sealed class GetItemAttribute : HookAttribute { }
public sealed class GetPageAttribute : HookAttribute { }
// Pre hooks run before the save and may still change the item; the plain ones run after it.
public sealed class PreCreateAttribute : HookAttribute { }
public sealed class CreateAttribute : HookAttribute { }
public sealed class PreUpdateAttribute : HookAttribute { }
public sealed class UpdateAttribute : HookAttribute { }
public sealed class PreDeleteAttribute : HookAttribute { }
public sealed class DeleteAttribute : HookAttribute { }
public sealed class PreLogicalDeleteAttribute : HookAttribute { }
public sealed class LogicalDeleteAttribute : HookAttribute { }
public sealed class ErrorAttribute : HookAttribute { }

// Verb groups. Read fires for each item a GetItem or GetPage returns. Write fires on every verb
// that changes data: create, update, delete and logical delete. An upsert runs it once.
public sealed class ReadAttribute : HookAttribute { }
public sealed class PreWriteAttribute : HookAttribute { }
public sealed class WriteAttribute : HookAttribute { }

// Runs before the read query, when there is no item yet: the method takes only the context, and
// the attribute names the entity it fires for. Throwing stops the read.
public sealed class PreReadAttribute : HookAttribute
{
    public Type Entity { get; }
    public PreReadAttribute(Type entity) => Entity = entity;
}

// Global lifecycle hooks. A hook for T fires for every item that is a T, so one hook on an
// interface covers every entity implementing it.
public static class Hooks
{
    static readonly List<Func<object, IHookContext, Task>> getItem = new();
    static readonly List<Func<object, IHookContext, Task>> getPage = new();
    static readonly List<Func<object, IHookContext, Task>> preCreate = new();
    static readonly List<Func<object, IHookContext, Task>> create = new();
    static readonly List<Func<object, IHookContext, Task>> preUpdate = new();
    static readonly List<Func<object, IHookContext, Task>> update = new();
    static readonly List<Func<object, IHookContext, Task>> preDelete = new();
    static readonly List<Func<object, IHookContext, Task>> delete = new();
    static readonly List<Func<object, IHookContext, Task>> preLogicalDelete = new();
    static readonly List<Func<object, IHookContext, Task>> logicalDelete = new();
    static readonly List<Action<Exception, IHookContext>> error = new();
    static readonly List<(Type Entity, Func<IHookContext, Task> Hook)> preRead = new();

    // ── Runners ──
    public static Task RunGetItem(object item, IHookContext context) => Run(getItem, item, context);
    public static Task RunGetPage<E>(List<E> page, IHookContext context) => Run(getPage, page, context);
    public static Task RunPreCreate(object item, IHookContext context) => Run(preCreate, item, context);
    public static Task RunCreate(object item, IHookContext context) => Run(create, item, context);
    public static Task RunPreUpdate(object item, IHookContext context) => Run(preUpdate, item, context);
    public static Task RunUpdate(object item, IHookContext context) => Run(update, item, context);
    public static Task RunPreDelete(object item, IHookContext context) => Run(preDelete, item, context);
    public static Task RunDelete(object item, IHookContext context) => Run(delete, item, context);
    public static Task RunPreLogicalDelete(object item, IHookContext context) => Run(preLogicalDelete, item, context);
    public static Task RunLogicalDelete(object item, IHookContext context) => Run(logicalDelete, item, context);
    public static void RunError(Exception exception, IHookContext context) => error.ForEach(x => x(exception, context));

    public static async Task RunPreRead<E>(IHookContext context)
    {
        foreach (var (entity, hook) in preRead)
            if (entity.IsAssignableFrom(typeof(E)))
                await hook(context);
    }

    static async Task Run(List<Func<object, IHookContext, Task>> hooks, object item, IHookContext context)
    {
        foreach (var hook in hooks)
            await hook(item, context);
    }

    // ── Registration ──

    // Runs every hook method in the entry assembly. Call once at startup.
    public static void Register()
    {
        foreach (var type in Assembly.GetEntryAssembly()!.GetTypes())
        foreach (var method in type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
        {
            var attribute = method.GetCustomAttributes().OfType<HookAttribute>().SingleOrDefault();
            if (attribute != null)
                Bind(method, attribute);
        }
    }

    static void Bind(MethodInfo method, HookAttribute attribute)
    {
        switch (attribute)
        {
            case ErrorAttribute:
                error.Add(BindDelegate<Action<Exception, IHookContext>>(method, attribute));
                break;

            case PreReadAttribute read:
                if (method.ReturnType == typeof(Task))
                    preRead.Add((read.Entity, BindDelegate<Func<IHookContext, Task>>(method, attribute)));
                else
                {
                    var sync = BindDelegate<Action<IHookContext>>(method, attribute);
                    preRead.Add((read.Entity, context => { sync(context); return Task.CompletedTask; }));
                }
                break;

            default:
                var parameter = method.GetParameters().FirstOrDefault()?.ParameterType;
                if (parameter == null)
                    throw Mismatch(method, attribute, "its first parameter must be the entity");

                if (attribute is GetPageAttribute && !(parameter.IsGenericType && parameter.GetGenericTypeDefinition() == typeof(IReadOnlyList<>)))
                    throw Mismatch(method, attribute, "its first parameter must be IReadOnlyList<T>");

                try
                {
                    typeof(Hooks)
                        .GetMethod(nameof(AddTyped), BindingFlags.NonPublic | BindingFlags.Static)!
                        .MakeGenericMethod(parameter)
                        .Invoke(null, new object[] { method, attribute });
                }
                catch (TargetInvocationException e) when (e.InnerException != null)
                {
                    ExceptionDispatchInfo.Capture(e.InnerException).Throw();
                }
                break;
        }
    }

    static void AddTyped<TArg>(MethodInfo method, HookAttribute attribute)
    {
        Func<TArg, IHookContext, Task> hook;
        if (method.ReturnType == typeof(Task))
            hook = BindDelegate<Func<TArg, IHookContext, Task>>(method, attribute);
        else
        {
            var sync = BindDelegate<Action<TArg, IHookContext>>(method, attribute);
            hook = (item, context) => { sync(item, context); return Task.CompletedTask; };
        }

        Func<object, IHookContext, Task> typed = (item, context) => item is TArg t ? hook(t, context) : Task.CompletedTask;

        // A page arrives as one list: Read runs the item hook on each of its rows.
        if (attribute is ReadAttribute)
        {
            getItem.Add(typed);
            getPage.Add(async (page, context) =>
            {
                foreach (var item in (System.Collections.IEnumerable)page)
                    await typed(item, context);
            });
            return;
        }

        foreach (var list in ListsOf(attribute))
            list.Add(typed);
    }

    static List<Func<object, IHookContext, Task>>[] ListsOf(HookAttribute attribute) => attribute switch
    {
        GetItemAttribute => new[] { getItem },
        GetPageAttribute => new[] { getPage },
        PreCreateAttribute => new[] { preCreate },
        CreateAttribute => new[] { create },
        PreUpdateAttribute => new[] { preUpdate },
        UpdateAttribute => new[] { update },
        PreWriteAttribute => new[] { preCreate, preUpdate, preDelete, preLogicalDelete },
        WriteAttribute => new[] { create, update, delete, logicalDelete },
        PreDeleteAttribute => new[] { preDelete },
        DeleteAttribute => new[] { delete },
        PreLogicalDeleteAttribute => new[] { preLogicalDelete },
        LogicalDeleteAttribute => new[] { logicalDelete },
        _ => throw new ArgumentException($"Unknown hook attribute {attribute.GetType().Name}"),
    };

    static TDelegate BindDelegate<TDelegate>(MethodInfo method, HookAttribute attribute) where TDelegate : Delegate
    {
        try
        {
            return (TDelegate)Delegate.CreateDelegate(typeof(TDelegate), method);
        }
        catch (ArgumentException e)
        {
            throw Mismatch(method, attribute, $"it must be static and match {typeof(TDelegate).Name}", e);
        }
    }

    static InvalidOperationException Mismatch(MethodInfo method, HookAttribute attribute, string reason, Exception? inner = null)
        => new($"[{attribute.GetType().Name.Replace("Attribute", "")}] {method.DeclaringType!.FullName}.{method.Name}: {reason}", inner);
}
