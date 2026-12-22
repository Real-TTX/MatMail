using MatMail.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace MatMail.Tests.Support;

/// <summary>What a database does at the worst moment: it fails in the middle of something, or lets several wait at the same row.</summary>
public static class DatabaseTrouble
{
    /// <summary>Every deletion from this table fails until <see cref="WorkAgainAsync"/>.</summary>
    public static Task FailOnDeleteAsync(this TestHost host, string table) => RunAsync(host,
        """
        CREATE FUNCTION gone() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'the server is gone'; END $$;
        CREATE TRIGGER gone BEFORE DELETE ON "TABLE" FOR EACH ROW EXECUTE FUNCTION gone();
        """.Replace("TABLE\"", table + "\"", StringComparison.Ordinal));

    public static Task WorkAgainAsync(this TestHost host) => RunAsync(host, "DROP FUNCTION gone() CASCADE;");

    /// <summary>Nobody else can write this person until <see cref="HeldUser.ReleaseAsync"/>; reading them goes on.</summary>
    public static async Task<HeldUser> HoldAsync(this TestHost host, User user)
    {
        IServiceScope scope = host.Scope();
        var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
        IDbContextTransaction transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlAsync($"""UPDATE "User" SET "UpdateDate" = now() WHERE "Id" = {user.Id}""");
        return new HeldUser(host, scope, transaction, user.Id);
    }

    private static Task<int> RunAsync(TestHost host, string sql) => host.ReadAsync(db => db.Database.ExecuteSqlRawAsync(sql));

    public sealed class HeldUser(TestHost host, IServiceScope scope, IDbContextTransaction transaction, long userId) : IAsyncDisposable
    {
        /// <summary>Until so many of these wait for the person (or have given an answer without waiting).</summary>
        public async Task WaitForAsync(params Task[] tasks)
        {
            for (int i = 0; i < 400; i++)
            {
                int waiting = await host.ReadAsync(db => db.Database
                    .SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'""").SingleAsync());
                if (waiting + tasks.Count(t => t.IsCompleted) >= tasks.Length)
                {
                    return;
                }

                await Task.Delay(25);
            }

            Assert.Fail("Nobody waits for the person.");
        }

        /// <summary>Lets the others go on; what they find is an account that was locked meanwhile, when <paramref name="locked"/> says so.</summary>
        public async Task ReleaseAsync(bool locked = false)
        {
            if (locked)
            {
                await scope.ServiceProvider.GetRequiredService<MatMailDbContext>().Database
                    .ExecuteSqlAsync($"""UPDATE "User" SET "LockedUntilDate" = now() + interval '5 minutes' WHERE "Id" = {userId}""");
            }

            await transaction.CommitAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            scope.Dispose();
        }
    }
}
