using System;
using System.Collections.Generic;
using System.Globalization;

namespace MonitorControl.Core.Tests;

/// <summary>
/// Assertion helpers for the hardware-independent checks. Kept in its own file because every test
/// class uses them: the trial-coordinator checks and the solar/curve checks have nothing else in
/// common, and leaving them inside one test file made that file look like it owned them.
/// </summary>
internal static class Check
{
    public static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new InvalidOperationException($"Expected <{expected}> but got <{actual}>.");
        }
    }

    public static void Equal<T>(T expected, T actual, double tolerance)
    {
        if (expected is null || actual is null)
        {
            throw new InvalidOperationException($"Expected <{expected}> but got <{actual}>.");
        }

        var left = Convert.ToDouble(expected, CultureInfo.InvariantCulture);
        var right = Convert.ToDouble(actual, CultureInfo.InvariantCulture);
        if (Math.Abs(left - right) > tolerance)
        {
            throw new InvalidOperationException(
                $"Expected <{left.ToString(CultureInfo.InvariantCulture)}> within " +
                $"{tolerance.ToString(CultureInfo.InvariantCulture)} of " +
                $"<{right.ToString(CultureInfo.InvariantCulture)}>.");
        }
    }

    public static void True(bool condition)
        => True(condition, "Expected the condition to hold.");

    public static void True(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static void False(bool condition)
        => False(condition, "Expected the condition to fail.");

    public static void False(bool condition, string message)
    {
        if (condition) throw new InvalidOperationException(message);
    }

    public static void InRange(double value, double minimum, double maximum)    {
        if (value < minimum || value > maximum)
        {
            throw new InvalidOperationException(
                $"Expected <{value.ToString(CultureInfo.InvariantCulture)}> to be within " +
                $"[{minimum.ToString(CultureInfo.InvariantCulture)}, " +
                $"{maximum.ToString(CultureInfo.InvariantCulture)}].");
        }
    }

    public static void Throws<TException>(Action action)
        where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                $"Expected <{typeof(TException).Name}> but got <{exception.GetType().Name}>: {exception.Message}",
                exception);
        }

        throw new InvalidOperationException($"Expected <{typeof(TException).Name}> but nothing was thrown.");
    }

    public static async Task ThrowsAsync<TException>(Func<Task> action)
        where TException : Exception
    {
        try
        {
            await action();
        }
        catch (TException)
        {
            return;
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                $"Expected <{typeof(TException).Name}> but got <{exception.GetType().Name}>: {exception.Message}",
                exception);
        }

        throw new InvalidOperationException($"Expected <{typeof(TException).Name}> but nothing was thrown.");
    }
}
