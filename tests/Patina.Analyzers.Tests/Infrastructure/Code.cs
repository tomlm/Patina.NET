namespace Patina.Analyzers.Tests.Infrastructure;

/// <summary>Wraps test members in a class with common usings and helper methods.</summary>
internal static class Code
{
    public static string Members(string members) => $$"""
        using System;
        using System.Buffers;
        using System.Collections.Generic;
        using System.IO;
        using System.Net.Http;
        using System.Runtime.InteropServices;
        using System.Text;
        using System.Threading.Tasks;
        using Patina;
        using Patina.Runtime;

        partial class C
        {
            static void Sink([Owns] Stream s) => s.Dispose();
            static void Borrow(Stream s) { }
            static bool Flag() => true;

        {{members}}
        }
        """;
}
