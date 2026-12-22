using MessagePack;

namespace AscNet.GameServer.Game;

/// <summary>
/// Runs one of the game's own request handlers on a session that is never connected, as the client would send the request,
/// and returns the response's result code (0 = done). The database tool uses this for steps the game already validates
/// (wearing equipment, outfits, switching skills, carrying a CUB), so the tool follows exactly the game's rules.
/// </summary>
internal static class OfflineRequests
{
    public static int Call<TRequest>(Session session, TRequest request, Action<Session, Packet.Request> handler)
    {
        object? answer = null;
        session.ResponseObserver = response => answer ??= response;
        try
        {
            handler(session, new Packet.Request
            {
                Id = 1,
                Name = typeof(TRequest).Name,
                Content = MessagePackSerializer.Serialize(request),
            });
        }
        finally
        {
            session.ResponseObserver = null;
        }
        if (answer is null)
            throw new InvalidOperationException($"{typeof(TRequest).Name} sent no response.");
        Type type = answer.GetType();
        object? code = type.GetField("Code")?.GetValue(answer) ?? type.GetProperty("Code")?.GetValue(answer);
        return code is int value ? value : 0;
    }
}
