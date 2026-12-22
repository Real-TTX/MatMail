using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MatMail.Migrations
{
    /// <summary>
    /// The account gets an address (<c>User.Email</c>); the login name becomes the optional second name (<c>Username</c>), the old contact address
    /// <c>ContactEmail</c>. Written by hand: EF took the renames for new columns. Everybody signs in afterwards with every name they signed in with
    /// before: an address goes to the owner of the mailbox or to the login name that is it, and one that two accounts could claim goes to neither.
    /// </summary>
    public partial class AccountEmail : Migration
    {
        // The own personal mailbox at home gives the address: the one that is the login name, else the active, primary, oldest one; never one that is
        // somebody else's name.
        private const string AddressOfTheOwnMailbox = """
            UPDATE "User" u SET "Email" = own."Address", "EmailConfirmedDate" = now()
            FROM (SELECT DISTINCT ON (m."OwnerUserId") m."OwnerUserId" AS "UserId", a."Address"
              FROM "MailboxAlias" a JOIN "Mailbox" m ON m."Id" = a."MailboxId"
              JOIN "User" o ON o."Id" = m."OwnerUserId" AND o."TenantId" = m."TenantId"
              WHERE m."Type" = 'Personal' AND o."Email" IS NULL AND a."Address" NOT LIKE '*@%' AND a."Address" = lower(a."Address") AND length(a."Address") <= 320
                AND NOT EXISTS (SELECT 1 FROM "User" x WHERE x."Id" <> o."Id" AND (x."Username" = a."Address" OR x."Email" = a."Address"))
              ORDER BY m."OwnerUserId", (a."Address" = o."Username") DESC, m."IsActive" DESC, a."IsPrimary" DESC, m."Id", a."Id") own
            WHERE u."Id" = own."UserId";
            """;

        // A login name that has become the address is no second name. The login of a directory stays: the directory finds the person by it.
        private const string NoSecondNameThatIsTheAddress = """
            UPDATE "User" SET "Username" = NULL WHERE "DirectoryId" IS NULL AND "Username" = "Email";
            """;

        // Nobody's mailbox gave an address, but the local login name is one, and it belongs to nobody else here: it becomes the address (not confirmed).
        private const string AddressOfTheLoginName = """
            UPDATE "User" u SET "Email" = u."Username", "Username" = NULL,
              "EmailConfirmedDate" = CASE WHEN EXISTS (SELECT 1 FROM "MailboxAlias" a JOIN "Mailbox" m ON m."Id" = a."MailboxId"
                 WHERE a."Address" = u."Username" AND m."OwnerUserId" = u."Id" AND m."Type" = 'Personal' AND m."TenantId" = u."TenantId") THEN now() END
            WHERE u."Email" IS NULL AND u."DirectoryId" IS NULL AND u."Username" = lower(u."Username") AND length(split_part(u."Username", '@', 1)) <= 64
              AND u."Username" ~ '^[a-z0-9_+-]+(\.[a-z0-9_+-]+)*@([a-z0-9]([a-z0-9-]*[a-z0-9])?\.)+[a-z0-9]([a-z0-9-]*[a-z0-9])?$'
              AND NOT EXISTS (SELECT 1 FROM "MailboxAlias" a JOIN "Mailbox" m ON m."Id" = a."MailboxId" WHERE a."Address" = u."Username"
                 AND NOT (m."Type" = 'Personal' AND m."OwnerUserId" IS NOT DISTINCT FROM u."Id" AND m."TenantId" = u."TenantId"))
              AND NOT EXISTS (SELECT 1 FROM "Domain" d WHERE d."Name" = split_part(u."Username", '@', 2) AND d."TenantId" <> u."TenantId");
            """;

        // A contact address that says the same is no second address.
        private const string NoContactThatIsTheAddress = """
            UPDATE "User" SET "ContactEmail" = NULL WHERE btrim("ContactEmail") = '' OR lower(btrim("ContactEmail")) = "Email";
            """;

        // The domains there are today count as confirmed: whoever has them has worked with them.
        private const string DomainsOfToday = """
            UPDATE "Domain" SET "VerifiedDate" = now();
            """;

        // Back again every account has a login name, and nobody loses the address they had.
        private const string OneNameAgain = """
            UPDATE "User" SET "Username" = COALESCE("Username", "Email"), "ContactEmail" = COALESCE("ContactEmail", "Email");
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.RenameColumn(name: "LoginName", table: "User", newName: "Username");
            migrationBuilder.RenameIndex(name: "IX_User_LoginName", table: "User", newName: "IX_User_Username");
            migrationBuilder.AlterColumn<string>(
                name: "Username",
                table: "User",
                type: "character varying(320)",
                maxLength: 320,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(320)",
                oldMaxLength: 320);

            migrationBuilder.RenameColumn(name: "Email", table: "User", newName: "ContactEmail");
            migrationBuilder.AddColumn<string>(name: "Email", table: "User", type: "character varying(320)", maxLength: 320, nullable: true);

            // Before the data and not after it: the steps look every address up in it (9,000 people: 0.2 s with it, 27 s without).
            migrationBuilder.CreateIndex(name: "IX_User_Email", table: "User", column: "Email", unique: true);

            migrationBuilder.AddColumn<DateTime>(name: "EmailConfirmedDate", table: "User", type: "timestamp with time zone", nullable: true);
            migrationBuilder.AddColumn<string>(name: "PendingEmail", table: "User", type: "character varying(320)", maxLength: 320, nullable: true);
            migrationBuilder.AddColumn<DateTime>(name: "VerifiedDate", table: "Domain", type: "timestamp with time zone", nullable: true);
            migrationBuilder.AddColumn<bool>(name: "TakesNewPeople", table: "Domain", type: "boolean", nullable: false, defaultValue: false);

            migrationBuilder.Sql(AddressOfTheOwnMailbox);
            migrationBuilder.Sql(NoSecondNameThatIsTheAddress);
            migrationBuilder.Sql(AddressOfTheLoginName);
            migrationBuilder.Sql(NoContactThatIsTheAddress);
            migrationBuilder.Sql(DomainsOfToday);

            migrationBuilder.AddCheckConstraint(name: "CK_User_Name", table: "User", sql: "\"Email\" IS NOT NULL OR \"Username\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(name: "CK_User_Name", table: "User");
            migrationBuilder.DropIndex(name: "IX_User_Email", table: "User");
            migrationBuilder.DropColumn(name: "TakesNewPeople", table: "Domain");
            migrationBuilder.DropColumn(name: "VerifiedDate", table: "Domain");

            migrationBuilder.Sql(OneNameAgain);

            migrationBuilder.DropColumn(name: "Email", table: "User");
            migrationBuilder.DropColumn(name: "EmailConfirmedDate", table: "User");
            migrationBuilder.DropColumn(name: "PendingEmail", table: "User");
            migrationBuilder.RenameColumn(name: "ContactEmail", table: "User", newName: "Email");
            migrationBuilder.AlterColumn<string>(
                name: "Username",
                table: "User",
                type: "character varying(320)",
                maxLength: 320,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(320)",
                oldMaxLength: 320,
                oldNullable: true);
            migrationBuilder.RenameIndex(name: "IX_User_Username", table: "User", newName: "IX_User_LoginName");
            migrationBuilder.RenameColumn(name: "Username", table: "User", newName: "LoginName");
        }
    }
}
