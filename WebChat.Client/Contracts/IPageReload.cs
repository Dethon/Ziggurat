namespace WebChat.Client.Contracts;

// The page loaded again from nothing, for the one state no store can be walked back from: it drew one
// person's last visit and turned out to be another's.
public interface IPageReload
{
    void Reload();
}