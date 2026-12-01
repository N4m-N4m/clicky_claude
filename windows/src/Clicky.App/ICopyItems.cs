using System.Windows;

namespace Clicky.App;

/// <summary>
/// Data under a right-click that offers text to copy ("Copy question", "Copy reply"):
/// the right-click menu lists these above the report items.
/// </summary>
public interface ICopyItems
{
    IEnumerable<KeyValuePair<string, string>> CopyItems();
}

/// <summary>A window that offers text to copy for a right-click on <paramref name="source"/> (its own state, not a data item).</summary>
public interface ICopySource
{
    IEnumerable<KeyValuePair<string, string>> CopyItems(DependencyObject source);
}
