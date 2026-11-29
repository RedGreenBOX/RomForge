using System.Xml;
using System.Xml.Linq;
namespace RomForge.Core;
public sealed record VintfHal(string Name,string Format,bool Override,IReadOnlyList<string> Versions,IReadOnlyList<string> Instances,bool? Optional=null);
public sealed record VintfDocument(string Kind,string? Type,string? TargetLevel,IReadOnlyList<VintfHal> Hals);
public static class VintfInventory
{
    public static VintfDocument Read(Stream source)
    {
        using var xml=XmlReader.Create(source,new XmlReaderSettings{DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=8*1024*1024});
        var root=XDocument.Load(xml).Root??throw new InvalidDataException("Empty VINTF document.");
        if(root.Name!="manifest"&&root.Name!="compatibility-matrix")throw new InvalidDataException("Invalid VINTF document.");
        var result=new List<VintfHal>();
        foreach(var hal in root.Elements("hal"))
        {
            if(result.Count>=10000)throw new InvalidDataException("Too many HALs.");
            string name=hal.Element("name")?.Value.Trim()??"";
            if(name.Length==0||name.Length>512)throw new InvalidDataException("Missing HAL name.");
            string format=(string?)hal.Attribute("format")??"hidl";
            var instances=hal.Elements("fqname").Select(e=>e.Value.Trim()).ToList();
            foreach(var iface in hal.Elements("interface"))
            {
                string prefix=iface.Element("name")?.Value.Trim()??"";
                foreach(var i in iface.Elements("instance"))
                    instances.Add(prefix+"/"+i.Value.Trim());
                foreach(var i in iface.Elements("regex-instance"))
                    instances.Add(prefix+"/[regex]"+i.Value.Trim());
            }
            result.Add(new(name,format,(string?)hal.Attribute("override")=="true",
                hal.Elements("version").Select(e=>e.Value.Trim()).ToArray(),instances.ToArray(),hal.Attribute("optional") is { } optional ? optional.Value switch {"true"=>true,"false"=>false,_=>null} : null));
        }
        return new(root.Name.LocalName,(string?)root.Attribute("type"),(string?)root.Attribute("target-level")??(string?)root.Attribute("level"),result.AsReadOnly());
    }
    // Advisory only: exact names absent from supplied providers; not a libvintf verdict.
    public static IReadOnlyList<string> MissingNames(VintfDocument requirements,IEnumerable<VintfDocument> providers)
    {
        var names=providers.SelectMany(d=>d.Hals).Select(h=>(h.Name,h.Format)).ToHashSet();
        return requirements.Hals.Where(h=>!names.Contains((h.Name,h.Format))).Select(h=>h.Format+":"+h.Name)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }
}
