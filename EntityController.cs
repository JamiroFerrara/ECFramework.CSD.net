using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

[Route("api/[controller]")]
[RequestHydrationFilter]
public partial class EntityController<E> : Controller, IHookContext where E : class, new()
{
    public DbContext ctx;
    public EntityController(DbContext ctx, IConfiguration configuration) { this.ctx = ctx; }

    [NonAction]
    public async Task<Response<E>> GetItem([FromBody] Request<E> req, Func<DbSet<E>, DbSet<E>> action)
    {
        return await Try<Response<E>>(async () =>
        {
            var ctx = this.ctx;
            var res = new Response<E>();

            // Get the DbSet instead of IQueryable
            IQueryable<E> query = ctx.Set<E>();

            if (req.Expressions != null && req.Expressions.Count > 0)
                query = ApplyWhere(query, req.Expressions, null, "");

            query = ApplyIncludes(query, ctx);
            query = ApplyOrderBy(query, req.OrderBy);

            var token = HttpContext?.RequestAborted ?? CancellationToken.None;

            res.item = await query
                .AsNoTracking()
                .FirstOrDefaultAsync(token);

            var found = res.item != null;

            if (res.item == null)
                res.item = new E();

            // A cacheable read answers 304 before the get-item hooks run: the
            // ETag carries the row and its updated timestamp.
            if (CanCacheRead() &&
                WriteCacheHeaders(BuildEtag(found ? 1 : 0, found ? UpdatedTimestampOf(res.item) : null, found ? GetEntityId(res.item) : null)))
                return res;

            await Hooks.RunGetItem(res.item, this);
            HydrateNavigationIdsString(res.item);
            // res.canRead = CanRead(actions);
            // res.canWrite = CanWrite(actions);

            return res;
        });
    }

    [NonAction]
    public async Task<Response<E>> GetPage<R>(Request<R> req, Func<IQueryable<E>, IQueryable<E>> action) where R : class, new()
    {
        return await Try<Response<E>>(async () =>
        {
            var ctx = this.ctx;
            // Get the queryable entity set
            IQueryable<E> query = ctx.Set<E>();
            req.PageSize = req.PageSize ?? 12;

            // If there are filters, dynamically apply them
            if (req.Expressions != null && req.Expressions.Count > 0)
                query = ApplyWhere(query, req.Expressions, null, "");

            query = ApplyIncludes(query, ctx);
            query = ApplyOrderBy(query, req.OrderBy);

            // Apply pagination
            var res = new Response<E>();

            query = action(query);

            var token = HttpContext?.RequestAborted ?? CancellationToken.None;

            // Counted before the page query so a revalidating request can be
            // answered with 304 before any rows are read.
            var count = await query.CountAsync(token);

            if (CanCacheRead() &&
                WriteCacheHeaders(await BuildEtagAsync(query, count, token)))
                return res;

            // Single query: one round-trip, the join de-duplicates in memory.
            res.items = (await query
                .AsNoTracking()
                .Skip((int)(req.Page * req.PageSize))
                .Take((int)req.PageSize)
                .ToListAsync(token)) as List<E>;

            await Hooks.RunGetPage(res.items, this);
            foreach (var item in res.items)
                HydrateNavigationIdsString(item);

            var size = ((decimal)count / req.PageSize) ?? new decimal(1);
            res.totalPages = (int)Math.Ceiling(size);
            res.totalItems = count;

            // res.canRead = CanRead(actions);
            // res.canWrite = CanWrite(actions);

            return res;
        });
    }

    [NonAction]
    public async Task<Response<E>> GetExcel<R>(Request<R> req, Func<IQueryable<E>, IQueryable<E>> action) where R : class, new()
    {
        req.Page = 0;
        req.PageSize = 999999999; //Max int
        var res = await this.GetPage<R>(req, action);
        if (!res.canRead)
            throw new Exception("Utente non ha permessi di lettura.");

        string fileName = typeof(E).Name + ".xlsx";
        byte[] excel = res.items.ToExcel(fileName, req.Schema);

        res.file = excel;
        res.fileName = fileName;
        return res;
    }

    [NonAction]
    public async Task<Response<E>> Create(List<E> items, Request<E> req, Func<DbSet<E>, DbSet<E>> action)
    {
        return await Try<Response<E>>(async () =>
        {
            var ctx = this.ctx;
            var res = new Response<E>();

            this.CheckReflectiveId(items);
            DbSet<E> query = ctx.Set<E>();
            query = action(query);

            if (items != null)
                foreach (var item in items)
                {
                    HydrateNavigationIds(item);
                    query.Add(item);
                    await Hooks.RunPreCreate(item, this);
                }

            await ctx.SaveChangesAsync();
            if (items != null)
                foreach (var item in items)
                    await Hooks.RunCreate(item, this);
            res.items = items;

            return res;
        });
    }

    [NonAction] //FIX: Multi update is broken and need to re-think this
    public async Task<Response<E>> Update([FromBody] Request<E> req, Func<IQueryable<E>, IQueryable<E>> action)
    {
        return await Try<Response<E>>(async () =>
        {
            var ctx = this.ctx;
            var res = new Response<E>(); //FIX: Throw error
            IQueryable<E> query = ctx.Set<E>();
            query = action(query);
            DbSet<E> dbSet = (DbSet<E>)query;

            // Find the entity to update: by Expressions filter, else by Item.Id.
            if (req.Expressions != null && req.Expressions.Count() > 0 && req.Items == null)
            {
                query = ApplyWhere(query, req.Expressions, null, "", true);
                res.item = query.FirstOrDefault();
            }
            else if (req.Item != null)
            {
                var id = GetEntityId(req.Item);
                if (id.HasValue && id.Value != Guid.Empty)
                    res.item = ctx.Find<E>(id.Value);
            }

            if (res.item != null)
            {
                SyncNavigationCollections(req.Item, res.item);
                await Hooks.RunPreUpdate(req.Item, this);
                ctx.Entry(res.item).CurrentValues.SetValues(req.Item);
                await ctx.SaveChangesAsync();
                await Hooks.RunUpdate(res.item, this);
            }

            //TODO: Multiupdates

            // res.canRead = CanRead(actions);
            // res.canWrite = CanWrite(actions);

            res.item = req.Item;
            return res;
        });
    }

    [NonAction]
    public virtual async Task<Response<E>> Upsert(E item, Func<DbSet<E>, DbSet<E>> action)
    {
        return await Try<Response<E>>(async () =>
        {
            var ctx = this.ctx;
            var res = new Response<E>();

            // File-backed entities are created via Upload (new S3 object), so a
            // generic create-or-update would silently corrupt them.
            if (typeof(S3Object).IsAssignableFrom(typeof(E)))
                throw new Exception($"Upsert is not supported for file-backed entity {typeof(E).Name}");

            var id = GetEntityId(item);

            // Empty/absent id → create.
            if (id == null || id.Value == Guid.Empty)
            {
                this.CheckReflectiveId(item);
                HydrateNavigationIds(item);

                DbSet<E> dbSet = ctx.Set<E>();
                dbSet = action(dbSet);
                dbSet.Add(item);

                await Hooks.RunPreCreate(item, this);
                await ctx.SaveChangesAsync();
                await Hooks.RunCreate(item, this);

                res.item = item;
                return res;
            }

            // Id given must already exist — a stale or mistyped id is an error.
            var existing = ctx.Find<E>(id.Value);
            if (existing == null)
                throw new Exception($"{typeof(E).Name} with Id {id.Value} was not found");

            SyncNavigationCollections(item, existing);
            await Hooks.RunPreUpdate(item, this);

            ctx.Entry(existing).CurrentValues.SetValues(item);
            await ctx.SaveChangesAsync();
            await Hooks.RunUpdate(existing, this);

            res.item = item;
            return res;
        });
    }


    [NonAction]
    public virtual async Task<Response<E>> Delete([FromBody] Request<E> req, Func<IQueryable<E>, IQueryable<E>> action)
    {
        return await Try<Response<E>>(async () =>
        {
            var ctx = this.ctx;
            var res = new Response<E>(); //FIX: Throw error
            IQueryable<E> query = ctx.Set<E>();
            query = action(query);
            DbSet<E> dbSet = (DbSet<E>)query;

            // If there are filters, dynamically apply them
            if (req.Expressions != null && req.Expressions.Count() > 0 && req.Items == null)
            {
                query = ApplyWhere(query, req.Expressions, null, "", true);
                var items = await query.ToListAsync();

                res.items = items;
                req.Items = items;
            }

            //This is a test edit

            //Multi Delete
            var removed = new List<E>();
            if (req.Items != null)
                foreach (var item in req.Items)
                {
                    var found_item = dbSet.FirstOrDefault(e => e == item);
                    if (found_item != null)
                    {
                        await Hooks.RunPreDelete(found_item, this);
                        dbSet.Remove(found_item);
                        removed.Add(found_item);
                    }
                }

            await ctx.SaveChangesAsync();
            foreach (var item in removed)
                await Hooks.RunDelete(item, this);

            // res.canRead = CanRead(actions);
            // res.canWrite = CanWrite(actions);

            return res;
        });
    }

    [NonAction]
    public virtual async Task<Response<E>> LogicalDelete([FromBody] Request<E> req, Func<IQueryable<E>, IQueryable<E>> action)
    {
        return await Try<Response<E>>(async () =>
        {
            var ctx = this.ctx;
            var res = new Response<E>();
            IQueryable<E> query = ctx.Set<E>();
            DbSet<E> dbSet = (DbSet<E>)query;
            query = action(query);

            // If there are filters, dynamically apply them
            if (req.Expressions != null && req.Expressions.Count > 0)
            {
                query = ApplyWhere(query, req.Expressions, null, "");
                res.items = await query.ToListAsync();
                req.Items = await query.ToListAsync();
            }

            await Hooks.RunPreLogicalDelete(res.item, this);

            //TODO: Multi logical delete

            await ctx.SaveChangesAsync();
            await Hooks.RunLogicalDelete(res.item, this);

            // res.canRead = CanRead(actions);
            // res.canWrite = CanWrite(actions);

            return res;
        });
    }
}
