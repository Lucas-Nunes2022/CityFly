namespace CityFly.Services;

public sealed class LanguageState
{
    public bool English { get; private set; }
    public event Action? Changed;

    public string Code => English ? "en" : "pt-BR";

    public void Set(bool english)
    {
        if (English == english)
            return;
        English = english;
        Changed?.Invoke();
    }

    public string T(string portuguese, string english) => English ? english : portuguese;
}
