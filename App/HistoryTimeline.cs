namespace MyDouyin;

// The server and SQLite both return newest first. The server supplies no
// watch timestamp: align shared IDs, never use a video's publication date.
internal sealed class HistoryTimeline(string[] local, bool cloud)
{
    internal bool Cloud { get; set; } = cloud;
    internal bool More => Cloud || offset<local.Length;
    internal bool HasLocal => offset<local.Length;
    int offset;

    internal List<string> Take(IEnumerable<string> remote, ISet<string> displayed)
    {
        string[] online=remote.Where(id=>id.Length!=0).Distinct().ToArray();
        if (online.Length==0) Cloud=false;
        var localPage=new List<string>(20);
        var positions=new List<int>(20);
        while(offset<local.Length && localPage.Count<20)
        {
            string id=local[offset++];
            if (displayed.Contains(id)) continue;
            localPage.Add(id);
            positions.Add(offset);
        }
        var result=new List<string>(online.Length+localPage.Count);
        var added=new HashSet<string>();
        void Add(string id)
        {
            if (!displayed.Contains(id) && added.Add(id)) result.Add(id);
        }
        int left=0,right=0;
        void Until(int a,int b)
        {
            while(left<a || right<b)
            {
                if(left<a) Add(localPage[left++]);
                if(right<b) Add(online[right++]);
            }
        }
        for (int i=0;i<localPage.Count;i++)
        {
            int match=Array.IndexOf(online,localPage[i],right);
            if(match<0)continue;
            Until(i,match);
            Add(localPage[left++]);
            right++;
        }
        // Local records after the final anchor may belong on the next
        // cloud page. Avoid resolving them one by one just before that page.
        if(left>0 && Cloud)
        {
            if(left<localPage.Count) offset=positions[left-1];
            Until(left,online.Length);
        }
        else Until(localPage.Count,online.Length);
        return result;
    }
}
