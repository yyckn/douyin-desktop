using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace MyDouyin;

// Windows ships SQLite. Only the numeric work ID is payload; rowid doubles
// as the UTC watch time for ordering and expiry. No media or account data.
internal sealed class HistoryStore(string root)
{
    internal static readonly string[] Options=["1天","3天","7天","14天","30天","3个月","6个月","1年"];
    internal static long Cutoff(DateTimeOffset now,string retention) => (retention switch
    {
        "1天"=>now.AddDays(-1),"3天"=>now.AddDays(-3),"7天"=>now.AddDays(-7),"14天"=>now.AddDays(-14),
        "3个月"=>now.AddMonths(-3),"6个月"=>now.AddMonths(-6),"1年"=>now.AddYears(-1),
        _=>now.AddDays(-30)
    }).ToUnixTimeMilliseconds();

    readonly object gate=new();
    string FileFor(string account) => Path.Combine(root,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(account)))+".db");

    const string Lib="winsqlite3.dll";
    [DllImport(Lib, CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern int sqlite3_open16(string path,out nint db);
    [DllImport(Lib)] static extern int sqlite3_close(nint db);
    [DllImport(Lib)] static extern int sqlite3_busy_timeout(nint db,int ms);
    [DllImport(Lib,CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern int sqlite3_prepare16_v2(nint db,string sql,int length,out nint stmt,nint tail);
    [DllImport(Lib)] static extern int sqlite3_step(nint stmt);
    [DllImport(Lib)] static extern int sqlite3_finalize(nint stmt);
    [DllImport(Lib)] static extern long sqlite3_column_int64(nint stmt,int index);
    [DllImport(Lib)] static extern int sqlite3_bind_int64(nint stmt,int index,long value);

    static void Check(int rc)
    {
        if(rc!=0)throw new IOException($"本机观看历史读写失败（SQLite {rc}）");
    }

    static void Execute(nint db,string sql,List<string>? output=null,params long[] parameters)
    {
        Check(sqlite3_prepare16_v2(db,sql,-1,out var stmt,0));
        try
        {
            for(int i=0;i<parameters.Length;i++) Check(sqlite3_bind_int64(stmt,i+1,parameters[i]));
            int rc;
            while((rc=sqlite3_step(stmt))==100)
                output?.Add(sqlite3_column_int64(stmt,0).ToString(CultureInfo.InvariantCulture));
            if(rc!=101)Check(rc);
        }
        finally { sqlite3_finalize(stmt); }
    }

    void Access(string path,long cutoff,Action<nint>? action=null)
    {
        lock(gate)
        {
            Directory.CreateDirectory(root);
            int rc=sqlite3_open16(path,out var db);
            try
            {
                Check(rc);
                Check(sqlite3_busy_timeout(db,1500));
                Execute(db,"CREATE TABLE IF NOT EXISTS history (id INTEGER NOT NULL UNIQUE)");
                Execute(db,"DELETE FROM history WHERE rowid<=?",null,cutoff);
                action?.Invoke(db);
            }
            finally { if(db!=0)sqlite3_close(db); }
        }
    }

    internal void Record(string account,string id,string retention,DateTimeOffset now)
    {
        if(!long.TryParse(id,NumberStyles.None,CultureInfo.InvariantCulture,out long number)||number<=0)return;
        Access(FileFor(account),Cutoff(now,retention),db=>Execute(db,
            "INSERT OR REPLACE INTO history(rowid,id) VALUES(max(?,coalesce((SELECT max(rowid)+1 FROM history),0)),?)",null,now.ToUnixTimeMilliseconds(),number));
    }

    internal string[] Read(string account,string retention,DateTimeOffset now)
    {
        List<string> ids=[];
        Access(FileFor(account),Cutoff(now,retention),db=>Execute(db,"SELECT id FROM history ORDER BY rowid DESC",ids));
        return ids.ToArray();
    }

    internal void Clear(string account) => Access(FileFor(account),long.MaxValue);

    internal void Clean(string retention,DateTimeOffset now)
    {
        if(!Directory.Exists(root))return;
        foreach(var file in Directory.EnumerateFiles(root,"*.db"))
            Access(file,Cutoff(now,retention));
    }
}
