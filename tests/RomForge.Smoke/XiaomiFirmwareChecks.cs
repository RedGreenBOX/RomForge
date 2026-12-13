using RomForge.Core;

internal static class XiaomiFirmwareChecks
{
    public static void Run()
    {
        const string html="""
          <a href="/firmware/onyx/stable/OS3.0.99.0.WOLMIXM/">old</a>
          <a href="https://xmfirmwareupdater.com/firmware/onyx/stable/OS3.0.304.0.WOLMIXM/">global legacy</a>
          <a href="/firmware/onyx/stable/OS4.0.2.0.XOLMIXM/">global Android 17</a>
          <a href="/firmware/onyx/stable/OS4.0.4.0.XOLCNXM/">china</a>
          <a href="/firmware/onyx/stable/OS3.0.303.0.WOLEUXM/">eea</a>
          <a href="/firmware/other/stable/OS4.0.5.0.XOLMIXM/">other</a>
          <a href="https://evil.example/firmware/onyx/stable/OS4.0.6.0.XOLMIXM/">untrusted</a>
          <a href="/firmware/onyx/beta/OS4.0.7.0.XOLMIXM/">beta</a>
          """;
        var rows=XiaomiFirmwareCatalog.Parse("onyx",html);
        if(rows.Length!=5)throw new Exception("Unexpected firmware catalog rows.");
        var global=XiaomiFirmwareCatalog.Select("onyx","Global",16,null,rows);
        if(global.Suggested?.Version!="OS3.0.304.0.WOLMIXM"||global.FlashApproved)
            throw new Exception("Firmware numeric sorting or approval failed.");
        if(XiaomiFirmwareCatalog.Select("onyx","MI",17,null,rows).Suggested?.Version!="OS4.0.2.0.XOLMIXM")
            throw new Exception("Android 17 Global release selection failed.");
        if(XiaomiFirmwareCatalog.Select("onyx","MI",16,"OS4.0.2.0.XOLMIXM",rows).Suggested!=null)
            throw new Exception("Cross-Android fallback accepted.");
        if(XiaomiFirmwareCatalog.Select("onyx","CN",17,null,rows).Suggested?.Version!="OS4.0.4.0.XOLCNXM")
            throw new Exception("China firmware mismatch.");
        if(XiaomiFirmwareCatalog.Select("onyx","MI",16,"OS3.0.99.0.WOLMIXM",rows).Suggested?.Version!="OS3.0.99.0.WOLMIXM")
            throw new Exception("Exact version selection failed.");
        if(XiaomiFirmwareCatalog.Select("onyx","EEA",16,null,rows).Suggested?.Region!="EU")
            throw new Exception("EEA alias failed.");
        try{XiaomiFirmwareCatalog.Parse("../onyx",html);throw new Exception("Unsafe codename accepted.");}
        catch(ArgumentException){}
        var ambiguous=rows.Concat(XiaomiFirmwareCatalog.Parse("onyx","<a href='/firmware/onyx/stable/OS3.0.305.0.WABMIXM/'>other product</a>"));
        if(XiaomiFirmwareCatalog.Select("onyx","MI",16,null,ambiguous).Suggested!=null)
            throw new Exception("Ambiguous product identity accepted.");
    }
}
