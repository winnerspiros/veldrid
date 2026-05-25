using System;
using System.Diagnostics;
using Veldrid.OpenGLBindings;
using static Veldrid.OpenGLBindings.OpenGLNative;
using static Veldrid.OpenGL.OpenGLUtil;

namespace Veldrid.OpenGL
{
    internal unsafe class OpenGLBuffer : DeviceBuffer, IOpenGLDeferredResource
    {
        public override uint SizeInBytes { get; }
        public override BufferUsage Usage { get; }

        public uint Buffer => buffer;

        /// <summary>
        ///     Non-null when the buffer is persistently mapped (GL_ARB_buffer_storage +
        ///     GL_MAP_PERSISTENT_BIT). Writes bypass Map/Unmap entirely.
        /// </summary>
        public byte* PersistentMappedPtr => persistentMappedPtr;

        /// <summary>True when the buffer was created with glBufferStorage + persistent mapping.</summary>
        public bool IsPersistentMapped => persistentMappedPtr != null;

        public override bool IsDisposed => disposeRequested;

        public override string Name
        {
            get => name;
            set
            {
                name = value;
                nameChanged = true;
            }
        }

        public bool Created { get; private set; }
        private readonly OpenGLGraphicsDevice gd;
        private uint buffer;
        private readonly bool dynamic;
        private bool disposeRequested;
        private byte* persistentMappedPtr;

        private string name;
        private bool nameChanged;

        public OpenGLBuffer(OpenGLGraphicsDevice gd, uint sizeInBytes, BufferUsage usage)
        {
            this.gd = gd;
            SizeInBytes = sizeInBytes;
            dynamic = (usage & BufferUsage.Dynamic) == BufferUsage.Dynamic;
            Usage = usage;
        }

        #region Disposal

        public override void Dispose()
        {
            if (!disposeRequested)
            {
                disposeRequested = true;
                gd.EnqueueDisposal(this);
            }
        }

        #endregion

        public void EnsureResourcesCreated()
        {
            if (!Created) CreateGLResources();

            if (nameChanged)
            {
                nameChanged = false;
                if (gd.Extensions.KhrDebug) SetObjectLabel(ObjectLabelIdentifier.Buffer, buffer, name);
            }
        }

        public void CreateGLResources()
        {
            Debug.Assert(!Created);

            bool usePersistent = dynamic && gd.Extensions.BufferStorage;

            if (gd.Extensions.ArbDirectStateAccess)
            {
                uint b;
                glCreateBuffers(1, &b);
                CheckLastError();

                buffer = b;

                if (usePersistent)
                {
                    // Use immutable storage with persistent + coherent mapping.
                    // This allows the buffer to stay mapped for its entire lifetime,
                    // eliminating per-frame glMapBufferRange/glUnmapBuffer overhead.
                    var flags = BufferStorageFlags.MapWrite
                              | BufferStorageFlags.MapPersistent
                              | BufferStorageFlags.MapCoherent
                              | BufferStorageFlags.DynamicStorage;
                    glNamedBufferStorage(buffer, SizeInBytes, null, flags);
                    CheckLastError();

                    persistentMappedPtr = (byte*)glMapNamedBufferRange(
                        buffer,
                        IntPtr.Zero,
                        SizeInBytes,
                        BufferAccessMask.Write | BufferAccessMask.Persistent | BufferAccessMask.Coherent);
                    CheckLastError();
                }
                else
                {
                    glNamedBufferData(
                        buffer,
                        SizeInBytes,
                        null,
                        dynamic ? BufferUsageHint.DynamicDraw : BufferUsageHint.StaticDraw);
                    CheckLastError();
                }
            }
            else
            {
                glGenBuffers(1, out buffer);
                CheckLastError();

                glBindBuffer(BufferTarget.CopyReadBuffer, buffer);
                CheckLastError();

                if (usePersistent)
                {
                    var flags = BufferStorageFlags.MapWrite
                              | BufferStorageFlags.MapPersistent
                              | BufferStorageFlags.MapCoherent
                              | BufferStorageFlags.DynamicStorage;
                    glBufferStorage(BufferTarget.CopyReadBuffer, SizeInBytes, null, flags);
                    CheckLastError();

                    persistentMappedPtr = (byte*)glMapBufferRange(
                        BufferTarget.CopyReadBuffer,
                        IntPtr.Zero,
                        (IntPtr)SizeInBytes,
                        BufferAccessMask.Write | BufferAccessMask.Persistent | BufferAccessMask.Coherent);
                    CheckLastError();
                }
                else
                {
                    glBufferData(
                        BufferTarget.CopyReadBuffer,
                        SizeInBytes,
                        null,
                        dynamic ? BufferUsageHint.DynamicDraw : BufferUsageHint.StaticDraw);
                    CheckLastError();
                }
            }

            Created = true;
        }

        public void DestroyGLResources()
        {
            // Persistent mapping is automatically unmapped on buffer deletion.
            persistentMappedPtr = null;
            uint b = buffer;
            glDeleteBuffers(1, ref b);
            CheckLastError();
        }
    }
}
