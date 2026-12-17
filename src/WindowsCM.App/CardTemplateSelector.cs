// SPDX-License-Identifier: GPL-3.0-or-later
using System.Windows;
using System.Windows.Controls;
using WindowsCM.Core.History;
using WindowsCM.Core.Popup;

namespace WindowsCM.App;

// Selects a lean DataTemplate per clipboard item kind so each realized card
// builds only its own visual branch instead of instantiating all 6-7 collapsed
// preview subtrees and ~50 value-converter bindings per card. Combined with
// VirtualizationMode=Recycling, WPF keeps a recycle pool per template kind.
public sealed class CardTemplateSelector : DataTemplateSelector
{
    public DataTemplate? TextTemplate { get; set; }
    public DataTemplate? CodeTemplate { get; set; }
    public DataTemplate? ImageTemplate { get; set; }
    public DataTemplate? CharacterTemplate { get; set; }
    public DataTemplate? FileTemplate { get; set; }
    public DataTemplate? AudioTemplate { get; set; }
    public DataTemplate? LinkTemplate { get; set; }

    public override DataTemplate? SelectTemplate(object? item, DependencyObject container)
    {
        if (item is not ClipboardItem clip)
        {
            return TextTemplate;
        }

        return clip.Kind switch
        {
            ItemKind.Code => CodeTemplate ?? TextTemplate,
            ItemKind.Image => ImageTemplate ?? TextTemplate,
            ItemKind.Character => CharacterTemplate ?? TextTemplate,
            ItemKind.Link => LinkTemplate ?? TextTemplate,
            ItemKind.File or ItemKind.Files =>
                MediaItemClassifier.IsAudioItem(clip, out _)
                    ? (AudioTemplate ?? FileTemplate ?? TextTemplate)
                    : (FileTemplate ?? TextTemplate),
            _ => ItemDisplayFormatter.TryGetLocalImagePath(clip) is not null
                ? (ImageTemplate ?? TextTemplate)
                : TextTemplate,
        };
    }
}
