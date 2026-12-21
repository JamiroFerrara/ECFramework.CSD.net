# ECFramework.CSD.net

CRUD controllers over EF Core for ASP.NET (net8). One line per entity gives it a full set of routes,
and app-wide hooks add behaviour around them.

Its types live in the global namespace.

## Setup

Reference the project, then in `Startup.ConfigureServices`:

```csharp
services.AddRequestBodyEndpointSelector();
Hooks.Register();
```

`Hooks.Register()` finds every hook method in the app at startup. Call it once.
Apps that use the S3 controllers also map the upload progress hub with `app.AddUploadHub()`.

## Controllers

One partial class per entity. The route is the class name without the `Controller` suffix:

```csharp
public partial class Job : EntityController<JOB>
{
    public new DbContext ctx;
    public Job(DbContext context, IConfiguration configuration) : base(context, configuration) { this.ctx = context; }
}
```

An entity stored in S3 uses the other constructor, which takes
`IHubContext<S3UploadProgressHub, IS3UploadProgressHub>` and `IAmazonS3` as well.

Each controller serves:

| Route | Verb | Does |
|---|---|---|
| `GetItem` | GET | the first row that matches the request |
| `GetPage` | GET | a page of rows: `Page`, `PageSize` (default 12), `OrderBy` |
| `GetExcel` | GET | the matching rows as an `.xlsx` in `file` |
| `Create` | POST | inserts a list of items |
| `Update` | PATCH | updates `Item` from the request body, found by its id or by `Expressions` |
| `Upsert` | POST | creates the item, or updates it when its id exists |
| `Delete` | DELETE | deletes the items in the body, or the rows `Expressions` matches |

`Expressions` filters the query. `OrderBy` takes `"Prop"` or `"Prop desc"`, dotted paths included.

Every route answers a `Response<E>`: `item` or `items`, `totalItems`, `totalPages`, and `file` with
`fileName` for downloads. A failure does not throw to the client. It comes back with the message in
`error`.

Extra routes go in more partials of the same class.

## Hooks

A hook is a static method with a hook attribute. It can sit in any class of the app. Its first
parameter is the entity it fires for. An interface there covers every entity that implements it.
It returns `void` or `Task`.

```csharp
public partial class AppHooks
{
    [PreWrite]
    static void CheckDates(EVENT item, IHookContext _)
    {
        if (item.EndDate < item.StartDate)
            throw new Exception("La data di fine deve essere successiva alla data di inizio");
    }
}
```

| Attribute | Runs |
|---|---|
| `PreCreate`, `PreUpdate`, `PreDelete`, `PreLogicalDelete` | before the save; may change the item or throw to stop it |
| `Create`, `Update`, `Delete`, `LogicalDelete` | after the save |
| `PreWrite` / `Write` | before / after every create, update, delete and logical delete |
| `Read` | on each item `GetItem` or `GetPage` returns |
| `GetItem` / `GetPage` | on the item, or on the whole page as `IReadOnlyList<T>` |
| `PreRead(typeof(T))` | before the read query; takes only `IHookContext`; throw to stop the read |
| `Error` | on any failure; takes `(Exception, IHookContext)` |

A hook that throws turns the request into an `error` response. `IHookContext` gives the hook the
`DbContext`, the `HttpContext` and the S3 client, which is null when the controller has none.

Hooks of one kind run in the order the startup scan finds them, which is not under your control.
Upsert runs the create or the update hooks, never both. Deleting a parent runs the pre-delete
hooks for the children it cascades to. The `LogicalDelete` action passes its hooks no item, so no
hook fires on a logical delete yet: not `PreLogicalDelete`, `LogicalDelete`, `PreWrite` or `Write`.

## Excel attributes

`GetExcel` uses `ExcelAlias("Header")`, `ExcelOmit` and `ExcelNested("Prop=Alias", …)` on the
entity's properties to name, skip and flatten columns.
