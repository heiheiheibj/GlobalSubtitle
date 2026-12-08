namespace GlobalSubtitle.Core.Translation;

public interface ITranslator
{
    event Action<string>? TranslationFailed
    {
        add { }
        remove { }
    }

    Task<string> TranslateAsync(
        string sourceText,
        bool isPartial,
        CancellationToken cancellationToken);
}
