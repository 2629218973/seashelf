using CommunityToolkit.Mvvm.Messaging;
using SeaShelf.Application.Abstractions;

namespace SeaShelf.Application;

public sealed class AppMessenger : IAppMessenger
{
    private readonly WeakReferenceMessenger messenger = new();

    public void Publish<TMessage>(TMessage message) where TMessage : class => messenger.Send(message);

    public void Subscribe<TRecipient, TMessage>(TRecipient recipient, Action<TRecipient, TMessage> handler)
        where TRecipient : class where TMessage : class =>
        messenger.Register<TRecipient, TMessage>(recipient, (target, message) => handler(target, message));

    public void Unsubscribe<TMessage>(object recipient) where TMessage : class =>
        messenger.Unregister<TMessage>(recipient);
}
