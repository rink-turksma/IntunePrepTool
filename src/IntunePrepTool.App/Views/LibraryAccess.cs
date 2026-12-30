using IntunePrepTool.Core.Library;

namespace IntunePrepTool.App.Views;

internal static class LibraryAccess
{
    // Both Settings and the browser can discover a replaced or inaccessible share.
    internal static LibrarySnapshot Check(LibraryLocation? saved, Func<Guid, LibraryIndex> index,
        Func<LibrarySnapshot> read)
    {
        if (saved is not { Mode: LibraryMode.NetworkShare }) return read();
        LibrarySnapshot snapshot;
        try { snapshot = read(); }
        catch (LibraryStorageException ex) when (ex.Error != LibraryError.Unavailable)
        {
            Block();
            throw;
        }
        if (snapshot.LibraryId != saved.LibraryId) Block();
        return snapshot;

        void Block()
        {
            try { index(saved.LibraryId).BlockOffline(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                throw new LibraryStorageException(LibraryError.AccessDenied,
                    "Library access could not be verified and the local index could not be blocked. Check local disk access.", ex);
            }
        }
    }
}
