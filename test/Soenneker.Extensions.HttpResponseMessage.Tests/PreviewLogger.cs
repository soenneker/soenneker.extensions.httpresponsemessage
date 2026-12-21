using System;
using Microsoft.Extensions.Logging;

namespace Soenneker.Extensions.HttpResponseMessage.Tests;

internal sealed class PreviewLogger : ILogger
{
    public string? Message { get; private set; }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        Message = formatter(state, exception);
    }
}
