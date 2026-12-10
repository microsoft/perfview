// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;

using FastSerialization;

namespace Microsoft.Diagnostics.Tracing.Computers
{
    /// <summary>
    /// Element-count helpers for reading persisted async-profiler data. FastSerialization readers do not expose the
    /// remaining stream length, so a corrupt count cannot be checked against it up front. Instead, negative counts are
    /// rejected and large counts are read into a buffer that grows as elements arrive, so a corrupt count fails at the
    /// end of the stream rather than by allocating its full size first.
    /// </summary>
    internal static class AsyncProfilerSerialization
    {
        /// <summary>The most elements preallocated from a serialized count before any element has been read.</summary>
        internal const int MaxInitialCapacity = 1024;

        /// <summary>
        /// Reads an element count and throws <see cref="SerializationException"/> when it is negative.
        /// </summary>
        internal static int ReadCount(Deserializer deserializer)
        {
            int count = deserializer.ReadInt();
            if (count < 0)
            {
                throw new SerializationException("Invalid async-profiler element count " + count + ".");
            }

            return count;
        }

        /// <summary>
        /// Returns the capacity to preallocate for <paramref name="count"/> elements read from the stream.
        /// </summary>
        internal static int InitialCapacity(int count)
        {
            return Math.Min(count, MaxInitialCapacity);
        }

        /// <summary>
        /// Reads <paramref name="count"/> elements, preallocating at most <see cref="MaxInitialCapacity"/> of them.
        /// </summary>
        internal static T[] ReadArray<T>(Deserializer deserializer, int count, Func<Deserializer, T> readElement)
        {
            if (count == 0)
            {
                return Array.Empty<T>();
            }

            if (count <= MaxInitialCapacity)
            {
                var result = new T[count];
                for (int i = 0; i < count; i++)
                {
                    result[i] = readElement(deserializer);
                }

                return result;
            }

            var elements = new List<T>(MaxInitialCapacity);
            for (int i = 0; i < count; i++)
            {
                elements.Add(readElement(deserializer));
            }

            return elements.ToArray();
        }

    }
}
