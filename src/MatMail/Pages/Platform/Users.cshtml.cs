using MatMail.Services;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Platform;

public class UsersModel(PlatformListService lists, IStringLocalizer<SharedResource> l) : PlatformListModel(lists)
{
    public PageResult<PlatformUserRow> Paged { get; private set; } = new(Array.Empty<PlatformUserRow>(), 0, 1, 1, Pager.DefaultPageSize);

    public async Task OnGetAsync()
    {
        await LoadTenantsAsync();
        Paged = await Lists.UsersAsync(Query);
        PageNumber = Paged.PageNumber;
    }

    /// <summary>Everything that signs the person in.</summary>
    public string SignInOf(PlatformUserRow person)
    {
        (bool Has, string Text)[] ways = [(person.WithPassword, l["Password"].Value), (person.WithDirectory, l["Directory"].Value), (person.WithIdentity, "MatIdentity")];
        string text = string.Join(" · ", ways.Where(w => w.Has).Select(w => w.Text));
        return text.Length == 0 ? "–" : text;
    }
}
