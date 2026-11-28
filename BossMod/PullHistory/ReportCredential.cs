using System.ComponentModel;
using System.Runtime.InteropServices;

namespace PullHistory;

internal static unsafe class ReportCredential
{
    private const string Target = "PullHistory/FFLogs";
    private const uint Generic = 1;
    [StructLayout(LayoutKind.Sequential)]
    private struct Credential
    {
        public uint Flags, Type;
        public char* TargetName;
        public char* Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint BlobSize;
        public byte* Blob;
        public uint Persist, AttributeCount;
        public void* Attributes;
        public char* TargetAlias;
        public char* UserName;
    }

    [DllImport("advapi32.dll", EntryPoint="CredWriteW", SetLastError=true)]
    private static extern bool Write(Credential* value, uint flags);
    [DllImport("advapi32.dll", EntryPoint="CredReadW", CharSet=CharSet.Unicode, SetLastError=true)]
    private static extern bool Read(string target,uint type,uint flags,out Credential* value);
    [DllImport("advapi32.dll", EntryPoint="CredDeleteW", CharSet=CharSet.Unicode, SetLastError=true)]
    private static extern bool Delete(string target,uint type,uint flags);
    [DllImport("advapi32.dll")]
    private static extern void CredFree(void* value);

    public static void Save(string id,string secret)
    {
        fixed(char* target=Target,user=id,password=secret)
        {
            var entry=new Credential {Type=Generic,TargetName=target,UserName=user,Blob=(byte*)password,BlobSize=checked((uint)secret.Length*2),Persist=2};
            if(!Write(&entry,0)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }

    public static (string Id,string Secret) Load()
    {
        if(!Read(Target,Generic,0,out var value)) throw new Win32Exception(Marshal.GetLastWin32Error());
        try {return (new string(value->UserName),new string((char*)value->Blob,0,checked((int)value->BlobSize/2)));}
        finally {CredFree(value);}
    }

    public static void Remove()
    {
        if(!Delete(Target,Generic,0) && Marshal.GetLastWin32Error()!=1168) throw new Win32Exception(Marshal.GetLastWin32Error());
    }
}
