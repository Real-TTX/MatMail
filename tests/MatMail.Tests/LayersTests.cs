using MatMail.Tests.Support;

namespace MatMail.Tests;

/// <summary>
/// A page shows what a service gives it: it asks no database itself. The pages that still do are named here; none may be added, and one that was rebuilt
/// leaves the list.
/// </summary>
public class LayersTests
{
    private static readonly string[] StillWithADatabase =
    [
        "Account/Rules/Edit.cshtml.cs",
        "Account/Rules/Index.cshtml.cs",
        "Admin/Accounts/Edit.cshtml.cs",
        "Admin/Accounts/Index.cshtml.cs",
        "Admin/Directories/Edit.cshtml.cs",
        "Admin/Directories/Import.cshtml.cs",
        "Admin/Directories/Index.cshtml.cs",
        "Admin/Queue/Details.cshtml.cs",
        "Admin/Queue/Index.cshtml.cs",
        "Admin/Relay/Edit.cshtml.cs",
        "Admin/Relay/Index.cshtml.cs",
        "Admin/Roles/Edit.cshtml.cs",
        "Admin/Roles/Index.cshtml.cs",
        "Admin/SenderChoices.cs",
        "Admin/Signatures/Edit.cshtml.cs",
        "Admin/Signatures/Index.cshtml.cs",
        "Admin/Templates/Edit.cshtml.cs",
        "Admin/Templates/Index.cshtml.cs",
        "Admin/Unassigned/Assign.cshtml.cs",
        "Admin/Unassigned/Index.cshtml.cs",
        "Platform/Backup/Index.cshtml.cs",
        "Platform/Backup/Plan.cshtml.cs",
        "Platform/Backup/Plans.cshtml.cs",
        "Platform/Backup/Restore.cshtml.cs",
        "Platform/Backup/RestoreConfirm.cshtml.cs",
        "Platform/Backup/Target.cshtml.cs",
        "Platform/Backup/Targets.cshtml.cs",
    ];

    [Fact]
    public void Only_the_pages_of_the_list_ask_the_database_themselves()
    {
        string pages = Path.Combine(AppSource.Folder, "Pages");
        List<string> found = Directory.EnumerateFiles(pages, "*.cs*", SearchOption.AllDirectories)
            .Where(file => File.ReadAllText(file).Contains("MatMailDbContext", StringComparison.Ordinal))
            .Select(file => Path.GetRelativePath(pages, file).Replace('\\', '/')).Order(StringComparer.Ordinal).ToList();

        Assert.Equal(StillWithADatabase.Order(StringComparer.Ordinal), found);
    }
}
