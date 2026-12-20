namespace Norn.Diagnostics.Tests;

public class LogRedactionTests
{
    [Fact]
    public void UserNameSegmentIsRedacted()
    {
        string target = LogRedaction.Target(new Uri("https://dav.example.com/remote.php/dav/calendars/Kevin/personal/"), "kevin");

        Assert.Equal("dav.example.com/remote.php/dav/calendars/~user/personal/", target);
    }

    [Fact]
    public void EmailSegmentIsRedactedWithoutAUserName()
    {
        string target = LogRedaction.Target(new Uri("https://dav.example.com/principals/users/kevin@example.com/"), userName: null);

        Assert.Equal("dav.example.com/principals/users/~user/", target);
    }

    [Fact]
    public void EncodedUserNameIsComparedDecoded()
    {
        string target = LogRedaction.Target(new Uri("https://dav.example.com/calendars/kevin%20b/tasks/"), "Kevin B");

        Assert.Equal("dav.example.com/calendars/~user/tasks/", target);
    }

    [Fact]
    public void EncodedEmailIsRedacted()
    {
        string target = LogRedaction.Target(new Uri("https://dav.example.com/calendars/kevin%40example.com/tasks/"), userName: null);

        Assert.Equal("dav.example.com/calendars/~user/tasks/", target);
    }

    [Fact]
    public void ItemNameIsRedacted()
    {
        string target = LogRedaction.Target(new Uri("https://dav.example.com/remote.php/dav/calendars/kevin/personal/1234-uid.ics"), "kevin");

        Assert.Equal("dav.example.com/remote.php/dav/calendars/~user/personal/~item.ics", target);
    }

    [Fact]
    public void QueryAndFragmentAreDropped()
    {
        string target = LogRedaction.Target(new Uri("https://dav.example.com/dav/?user=kevin&token=secret#frag"), "kevin");

        Assert.Equal("dav.example.com/dav/", target);
    }

    [Fact]
    public void WithoutAUserNameOnlyEmailsAndItemsAreRedacted()
    {
        string target = LogRedaction.Target(new Uri("https://dav.example.com/calendars/kevin/personal/a.ics"), userName: null);

        Assert.Equal("dav.example.com/calendars/kevin/personal/~item.ics", target);
    }

    [Fact]
    public void RootPathIsKept()
    {
        Assert.Equal("dav.example.com/", LogRedaction.Target(new Uri("https://dav.example.com"), "kevin"));
    }
}
