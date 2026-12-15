using System;
using System.Text;
using Patina.Runtime;
using MsObjectPool = Microsoft.Extensions.ObjectPool;

namespace Patina.Runtime.Tests;

/// <summary>
/// Patina.Runtime's <see cref="ObjectPool{T}"/> beside Microsoft.Extensions.ObjectPool's, in one file: the simple names
/// are the same on purpose, and an alias for one namespace keeps them apart.
/// </summary>
public partial class BothObjectPoolsTests
{
    [Recyclable]
    public sealed partial class Message : IDisposable
    {
        public int Id;

        public Message(int id) => Id = id;
    }

    [Fact]
    public void Both_Pools_In_One_File()
    {
        // Patina's: New(args) runs the constructor on a reused object; disposing returns it.
        var first = ObjectPool<Message>.Shared.New(1);
        first.Dispose();
        using var second = ObjectPool<Message>.Shared.New(2);
        Assert.Equal(2, second.Id);

        // Microsoft's: Get and Return, with a policy that creates and resets.
        var builders = MsObjectPool.ObjectPool.Create(new MsObjectPool.StringBuilderPooledObjectPolicy());
        var builder = builders.Get();
        try
        {
            builder.Append("id ").Append(second.Id);
            Assert.Equal("id 2", builder.ToString());
        }
        finally
        {
            builders.Return(builder);
        }
    }

    [Fact]
    public void The_Names_Resolve_To_Different_Types()
    {
        Assert.Equal("Patina.Runtime", typeof(ObjectPool<Message>).Namespace);
        Assert.Equal("Microsoft.Extensions.ObjectPool", typeof(MsObjectPool.ObjectPool<StringBuilder>).Namespace);
    }
}
