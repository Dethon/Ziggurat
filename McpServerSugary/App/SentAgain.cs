using Microsoft.EntityFrameworkCore;

namespace McpServerSugary.App;

// The app names a new record itself (`?id=`), the same name each time one sheet or one meal is sent: when the
// answer is lost on the way nobody can say whether the record was kept, and she sends it again, perhaps corrected.
// One kept already is then saved as it now says, as a change naming nothing it loaded is (StaleEdits), so there is
// never a second. An installed app from before this names nothing, and its records are always new.
public static class SentAgain
{
    public static Task<bool> IsKeptAsync<T>(this DbSet<T> records, Guid named, CancellationToken ct) where T : class =>
        records.AnyAsync(record => EF.Property<Guid>(record, "Id") == named, ct);
}