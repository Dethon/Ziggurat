namespace Domain.Contracts;

public interface ILanguageDetector
{
    // The ISO 639-1 code of the language the text is surely in, among those the detector was built
    // for; null when it cannot tell, which is an answer and not a failure.
    string? Detect(string text);
}