using Amazon.S3;
using Amazon.S3.Transfer;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.Builder;

public partial class EntityController<E> : Controller where E : class, new()
{
    public IAmazonS3 s3Client;
    DbContext IHookContext.ctx => ctx;
    IAmazonS3 IHookContext.s3Client => s3Client;
    private IHubContext<S3UploadProgressHub, IS3UploadProgressHub> hubContext;

    public EntityController(IHubContext<S3UploadProgressHub, IS3UploadProgressHub> hubContext, IAmazonS3 s3Client, DbContext ctx, IConfiguration configuration)
    {
        this.s3Client = s3Client;
        this.ctx = ctx;
        this.hubContext = hubContext;
    }

    [HttpPost("Upload")]
    public virtual async Task<Response<E>> _Upload(E item, string connectionId) => await Upload(item, connectionId, query => query);

    [NonAction]
    public virtual async Task<Response<E>> Upload(E item, string connectionId, Func<DbSet<E>, DbSet<E>> action)
    {
        //BUG: Context disappears in Try(() => ) for some fucking reason

        if (item is null)
            return new Response<E> { error = "Entity must be not null" };

        if (item is not S3Object s3Item)
            return new Response<E> { error = "Entity must be a S3Object" };

        if (s3Item.file == null || s3Item.file.Length == 0)
            return new Response<E> { error = "One of the files is empty" };

        var res = new Response<E>();

        this.CheckReflectiveId(item);
        DbSet<E> query = ctx.Set<E>();
        query = action(query);

        s3Item.Id = Guid.NewGuid();
        string key = $"{s3Item.Id}/{s3Item.Name}";

        var client = this.hubContext.Clients.Client(connectionId);
        using (var stream = s3Item.file.OpenReadStream())
        {
            stream.Position = 0; // Ensure correct read position

            var fileTransferUtility = new TransferUtility(s3Client);
            var putRequest = new TransferUtilityUploadRequest
            {
                BucketName = S3Configuration.BucketName,
                Key = key,
                InputStream = stream,
                ContentType = s3Item.MimeType,
                DisablePayloadSigning = true,
                DisableDefaultChecksumValidation = true //NOTE: This is disabled, not needed for putRequest
            };
            // Cache at Cloudflare edge for 1 year (images only — immutable breaks audio seeking)
            if (s3Item.MimeType?.StartsWith("image/") == true)
                putRequest.Headers["Cache-Control"] = "public, max-age=31536000, immutable";

            putRequest.UploadProgressEvent += async (s, e) =>
            {
                if (connectionId != null)
                {
                    await client.onProgress(((e.TransferredBytes / (double)e.TotalBytes) * 100).ToString());
                    await client.onMessage("Uploading to bucket..");
                }
            };

            await fileTransferUtility.UploadAsync(putRequest);
            await client.onMessage("Upload complete!");
        }

        HydrateNavigationIds(item);
        query.Add(item);
        await Hooks.RunPreCreate(item, this);

        if (item is IModifiable modifiable)
            modifiable.ModDate = DateTime.Now;

        await ctx.SaveChangesAsync();
        await Hooks.RunCreate(item, this);
        res.item = item;

        return res;
    }
}
