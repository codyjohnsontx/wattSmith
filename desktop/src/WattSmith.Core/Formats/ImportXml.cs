using System.Text;
using System.Xml;

namespace WattSmith.Core.Formats;

internal sealed class XmlElement(string name)
{
    private readonly StringBuilder text = new();

    public string Name { get; } = name;
    public List<KeyValuePair<string, string>> Attributes { get; } = [];
    public List<XmlElement> Children { get; } = [];

    // The text directly inside the element, without its children's.
    public string Text => text.ToString();

    public void Append(string value) => text.Append(value);

    public XmlElement? Child(string name) => Children.Find(child => child.IsNamed(name));

    // Hand-edited files vary in case.
    public bool IsNamed(string name) => Name.Equals(name, StringComparison.OrdinalIgnoreCase);
}

// Reads untrusted XML into a small tree: no document type, nothing fetched, and limits
// on characters, elements and nesting. The reader does not recurse, so a deeply nested
// file cannot overflow the stack.
internal static class ImportXml
{
    // Escaping a bare "&" makes it five characters.
    private static readonly XmlReaderSettings Settings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersInDocument = 5 * ImportLimits.MaxBytes,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
    };

    // Throws XmlException for anything that is not well-formed or over a limit.
    public static XmlElement Parse(string text)
    {
        using var reader = XmlReader.Create(new StringReader(text), Settings);
        var open = new Stack<XmlElement>();
        XmlElement? root = null;
        var count = 0;
        while (reader.Read())
        {
            switch (reader.NodeType)
            {
                case XmlNodeType.Element:
                    if (++count > ImportLimits.MaxXmlElements || reader.Depth > ImportLimits.MaxXmlDepth)
                    {
                        throw new XmlException("too many or too deeply nested elements");
                    }
                    var element = new XmlElement(reader.LocalName);
                    var isEmpty = reader.IsEmptyElement;
                    while (reader.MoveToNextAttribute()) element.Attributes.Add(new(reader.Name, reader.Value));
                    if (open.TryPeek(out var parent)) parent.Children.Add(element);
                    root ??= element;
                    if (!isEmpty) open.Push(element);
                    break;
                case XmlNodeType.EndElement:
                    open.Pop();
                    break;
                case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace:
                    if (open.TryPeek(out var owner)) owner.Append(reader.Value);
                    break;
            }
        }
        return root ?? throw new XmlException("no root element");
    }
}
