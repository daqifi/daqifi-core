using System;

namespace Daqifi.Core.Device.Internal;

/// <summary>
/// Raises an event one subscriber at a time, so one that throws stops neither the device nor the
/// subscribers added after it.
/// </summary>
/// <remarks>
/// Invoking a multicast delegate stops at the first exception, so a <c>try</c> around the whole of
/// it protects the caller but silently starves every later subscriber (issues #560, #1247).
/// </remarks>
internal static class EventRaiser
{
    /// <summary>
    /// Invokes each subscriber of <paramref name="handler"/> in order, containing what it throws.
    /// </summary>
    /// <remarks>
    /// Runs for every stream frame, so it allocates nothing itself:
    /// <see cref="Delegate.EnumerateInvocationList"/> walks the list without the array
    /// <see cref="Delegate.GetInvocationList"/> builds. Pass a static method or a <c>static</c>
    /// lambda as <paramref name="onSubscriberThrew"/>; one that captures would be allocated on
    /// every raise, thrown or not.
    /// </remarks>
    /// <param name="handler">The event delegate, or <c>null</c> when nothing is subscribed.</param>
    /// <param name="sender">The object that declares the event.</param>
    /// <param name="args">The event arguments, shared by every subscriber.</param>
    /// <param name="eventName">The event's name, for the report.</param>
    /// <param name="onSubscriberThrew">
    /// Reports a subscriber's exception. Must not throw. <c>null</c> ignores the exception.
    /// </param>
    internal static void Raise<TSender, TArgs>(
        EventHandler<TArgs>? handler,
        TSender sender,
        TArgs args,
        string eventName,
        Action<TSender, string, Exception>? onSubscriberThrew)
        where TSender : class
    {
        foreach (var subscriber in Delegate.EnumerateInvocationList(handler))
        {
            try
            {
                subscriber(sender, args);
            }
            catch (Exception ex)
            {
                onSubscriberThrew?.Invoke(sender, eventName, ex);
            }
        }
    }

    /// <summary>
    /// The same for an event that carries no arguments.
    /// </summary>
    /// <inheritdoc cref="Raise{TSender, TArgs}"/>
    internal static void Raise<TSender>(
        EventHandler? handler,
        TSender sender,
        string eventName,
        Action<TSender, string, Exception>? onSubscriberThrew)
        where TSender : class
    {
        foreach (var subscriber in Delegate.EnumerateInvocationList(handler))
        {
            try
            {
                subscriber(sender, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                onSubscriberThrew?.Invoke(sender, eventName, ex);
            }
        }
    }
}
