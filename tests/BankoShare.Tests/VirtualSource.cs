using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using BankoShare.Core;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class VirtualSource : IDataObject
{
    public static void Verify()
    {
        using var files = VirtualFiles.Read(new VirtualSource(), 1, 2);
        T.Check(files.Paths.Length == 2 && Path.GetFileName(files.Paths[0]) == "ışık.txt" &&
            File.ReadAllBytes(files.Paths[0]).SequenceEqual(new byte[]{ 10, 11 }) &&
            File.ReadAllBytes(files.Paths[1]).SequenceEqual(new byte[]{ 12, 13 }), "virtual file indexing");
    }
    [DllImport("ole32.dll", PreserveSig=false)]
    private static extern void CreateStreamOnHGlobal(nint data, bool free, out IStream stream);
    public void GetData(ref FORMATETC f, out STGMEDIUM m)
    {
        if (f.lindex == 1)
        {
            CreateStreamOnHGlobal(0,true,out var stream);
            stream.Write([12,13],2,0);
            stream.Seek(0,0,0);
            m = new() { tymed = TYMED.TYMED_ISTREAM, unionmember = Marshal.GetComInterfaceForObject(stream,typeof(IStream)) };
            return;
        }
        byte[] b = f.lindex == -1 ? new byte[1188] : [10,11];
        if (f.lindex == -1)
        {
            b[0]=2;
            for(int i=0;i<2;i++)
            {
                int at=4+i*592;
                b[at]=64; b[at+68]=2;
                System.Text.Encoding.Unicode.GetBytes(i==0?"ışık.txt":"diğer.txt").CopyTo(b,at+72);
            }
        }
        m = new() { tymed=TYMED.TYMED_HGLOBAL, unionmember=Marshal.AllocHGlobal(b.Length) };
        Marshal.Copy(b,0,m.unionmember,b.Length);
    }
    public void GetDataHere(ref FORMATETC f,ref STGMEDIUM m)=>throw new NotImplementedException();
    public int QueryGetData(ref FORMATETC f)=>0;
    public int GetCanonicalFormatEtc(ref FORMATETC f,out FORMATETC c)=>throw new NotImplementedException();
    public void SetData(ref FORMATETC f,ref STGMEDIUM m,bool r)=>throw new NotImplementedException();
    public IEnumFORMATETC EnumFormatEtc(DATADIR d)=>throw new NotImplementedException();
    public int DAdvise(ref FORMATETC f,ADVF a,IAdviseSink s,out int c)=>throw new NotImplementedException();
    public void DUnadvise(int c)=>throw new NotImplementedException();
    public int EnumDAdvise(out IEnumSTATDATA? e)=>throw new NotImplementedException();
}
