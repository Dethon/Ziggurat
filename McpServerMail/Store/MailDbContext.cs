using Domain.DTOs.Channel;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace McpServerMail.Store;

// What is kept of every linked mailbox. A context is opened for one person (MailStore.For) and its query filters keep to
// their mailboxes in every read, update and delete, so no query has a predicate to forget.
public sealed class MailDbContext(DbContextOptions<MailDbContext> options) : DbContext(options)
{
    // Null is nobody's: the factory's own context, which must say IgnoreQueryFilters to read anything.
    public Account? Owner { get; init; }

    private string? OwnerUserId => Owner?.UserId;
    private string? OwnerTenantId => Owner?.TenantId;

    public DbSet<Mailbox> Mailboxes => Set<Mailbox>();
    public DbSet<Folder> Folders => Set<Folder>();
    public DbSet<Message> Messages => Set<Message>();
    public DbSet<Draft> Drafts => Set<Draft>();
    public DbSet<Contact> Contacts => Set<Contact>();
    public DbSet<Operation> Operations => Set<Operation>();
    public DbSet<OperationStep> Steps => Set<OperationStep>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var mailbox = modelBuilder.Entity<Mailbox>();
        mailbox.HasIndex(m => m.LinkId).IsUnique();
        mailbox.HasIndex(m => new { m.TenantId, m.UserId, m.Directory }).IsUnique();
        mailbox.HasQueryFilter(m => m.UserId == OwnerUserId && m.TenantId == OwnerTenantId);

        var folder = modelBuilder.Entity<Folder>();
        folder.HasIndex(f => new { f.MailboxId, f.ProviderId }).IsUnique();
        folder.Property(f => f.Role).HasConversion<string>();
        folder.HasQueryFilter(f => f.Mailbox.UserId == OwnerUserId && f.Mailbox.TenantId == OwnerTenantId);

        var message = modelBuilder.Entity<Message>();
        message.HasKey(m => new { m.MailboxId, m.Number });
        message.HasIndex(m => new { m.MailboxId, m.ProviderId }).IsUnique();
        message.HasIndex(m => new { m.FolderId, m.ReceivedAt });
        message.HasIndex(m => new { m.MailboxId, m.ThreadId });
        // Those that left are few among all there are, and asked for every minute.
        message.HasIndex(m => m.LeftAt).HasFilter($"\"{nameof(Message.LeftAt)}\" IS NOT NULL");
        message.Property(m => m.Importance).HasConversion<string>();
        message.HasOne(m => m.Folder).WithMany().HasForeignKey(m => m.FolderId).OnDelete(DeleteBehavior.SetNull);
        message.HasQueryFilter(m => m.Mailbox.UserId == OwnerUserId && m.Mailbox.TenantId == OwnerTenantId);

        var draft = modelBuilder.Entity<Draft>();
        draft.HasKey(d => new { d.MailboxId, d.Number });
        draft.HasOne(d => d.Message).WithOne().HasForeignKey<Draft>(d => new { d.MailboxId, d.Number });
        draft.HasQueryFilter(d => d.Message.Mailbox.UserId == OwnerUserId && d.Message.Mailbox.TenantId == OwnerTenantId);

        var contact = modelBuilder.Entity<Contact>();
        contact.HasKey(c => new { c.MailboxId, c.Number });
        contact.HasIndex(c => new { c.MailboxId, c.ProviderId }).IsUnique();
        contact.HasQueryFilter(c => c.Mailbox.UserId == OwnerUserId && c.Mailbox.TenantId == OwnerTenantId);

        var operation = modelBuilder.Entity<Operation>();
        operation.HasKey(o => new { o.MailboxId, o.Number });
        operation.Property(o => o.StoppedBy).HasConversion<string>();
        operation.HasQueryFilter(o => o.Mailbox.UserId == OwnerUserId && o.Mailbox.TenantId == OwnerTenantId);

        // Thousands to an operation, so what they are is kept as numbers.
        var step = modelBuilder.Entity<OperationStep>();
        step.HasKey(s => new { s.MailboxId, s.OperationNumber, s.Place });
        step.HasOne(s => s.Operation).WithMany(o => o.Steps).HasForeignKey(s => new { s.MailboxId, s.OperationNumber });
        step.HasQueryFilter(s =>
            s.Operation.Mailbox.UserId == OwnerUserId && s.Operation.Mailbox.TenantId == OwnerTenantId);
    }

    // SQLite has no instant of its own and EF will not order by its text form: seconds sort, and mail is timed to one.
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) =>
        configurationBuilder.Properties<DateTimeOffset>().HaveConversion<InSeconds>();

    private sealed class InSeconds() : ValueConverter<DateTimeOffset, long>(
        value => value.ToUnixTimeSeconds(), stored => DateTimeOffset.FromUnixTimeSeconds(stored));
}

// What `dotnet ef migrations add` builds the model from, so the tool never has to boot the server.
public sealed class MailDesignTimeContextFactory : IDesignTimeDbContextFactory<MailDbContext>
{
    public MailDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<MailDbContext>().UseSqlite("Data Source=mail.db").Options);
}