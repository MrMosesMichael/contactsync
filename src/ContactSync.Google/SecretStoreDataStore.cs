using ContactSync.Core.Abstractions;
using Google.Apis.Json;
using Google.Apis.Util.Store;

namespace ContactSync.Google;

/// <summary>Adapts Google's token storage interface onto our encrypted secret store.</summary>
internal sealed class SecretStoreDataStore(ISecretStore store) : IDataStore
{
    private const string Prefix = "google.";

    private static string Name<T>(string key) => $"{Prefix}{typeof(T).Name}.{key}";

    public Task StoreAsync<T>(string key, T value)
    {
        store.Set(Name<T>(key), NewtonsoftJsonSerializer.Instance.Serialize(value));
        return Task.CompletedTask;
    }

    public Task DeleteAsync<T>(string key)
    {
        store.Delete(Name<T>(key));
        return Task.CompletedTask;
    }

    public Task<T> GetAsync<T>(string key)
    {
        var json = store.Get(Name<T>(key));
        return Task.FromResult(json is null ? default! : NewtonsoftJsonSerializer.Instance.Deserialize<T>(json));
    }

    public Task ClearAsync()
    {
        foreach (var name in store.List(Prefix)) store.Delete(name);
        return Task.CompletedTask;
    }
}
