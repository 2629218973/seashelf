using Microsoft.EntityFrameworkCore;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;

namespace SeaShelf.Data;

public sealed class LibraryRepository(
    IDbContextFactory<SeaShelfDbContext> factory, IDbWriteGate gate, TimeProvider? clock = null) : ILibraryRepository
{
    private readonly RepositoryWrites writes = new(factory, gate);
    private readonly TimeProvider time = clock ?? TimeProvider.System;

    public async Task<IReadOnlyList<Library>> GetLibrariesAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Libraries.AsNoTracking().OrderBy(x => x.Id)
            .Select(x => new Library(x.Id, x.Type, x.RootPath, x.Enabled)).ToArrayAsync(ct).ConfigureAwait(false);
    }

    public Task<Library> AddLibraryAsync(LibraryType type, string rootPath, CancellationToken ct = default) =>
        writes.RunAsync(async db =>
        {
            var root = ItemValues.FullPath(rootPath);
            var existing = await db.Libraries.SingleOrDefaultAsync(x => x.Type == type && x.RootPath == root, ct)
                .ConfigureAwait(false);
            if (existing != null)
                return existing.ToModel();

            var library = new LibraryRow { Type = type, RootPath = root, CreatedAt = time.GetUtcNow() };
            db.Libraries.Add(library);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return library.ToModel();
        }, ct);

    public Task<bool> RemoveLibraryAsync(long libraryId, CancellationToken ct = default) =>
        writes.RunAsync(async db => await db.Libraries.Where(x => x.Id == libraryId)
            .ExecuteDeleteAsync(ct).ConfigureAwait(false) != 0, ct);
}
