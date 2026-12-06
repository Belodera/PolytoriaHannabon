// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Polytoria.Scripting.Luau;

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
public delegate int LuaFunction(IntPtr state);

public partial class LuaState : IDisposable
{
	private IntPtr _state;
	internal readonly Castella? CastellaPool;
	private readonly LuaState? _parent;
	private readonly bool _ownsState;
	private bool _disposed;

	public const int LUA_MULTRET = -1;
	public const int LUAI_MAXCSTACK = 8000;
	public const int LUA_REGISTRYINDEX = -LUAI_MAXCSTACK - 2000;
	public const int LUA_ENVIRONINDEX = -LUAI_MAXCSTACK - 2001;
	public const int LUA_GLOBALSINDEX = -LUAI_MAXCSTACK - 2002;
	private readonly object _lock;
	private static readonly object PinGate = new();
	private static readonly System.Collections.Concurrent.ConcurrentDictionary<IntPtr, object> UnpooledGates = new();

	public IntPtr State => CheckedState;
	public LuaState? Parent => _parent;
    public bool IsAlive => IsCastellaValid && (Status() == LuaStatus.OK || Status() == LuaStatus.Yield || Status() == LuaStatus.Break);
	public bool Loaded { get; set; } = false;

	private static readonly Dictionary<LuaUserdataDestructor, GCHandle> _pinnedDestructors = [];
	private static readonly Dictionary<IntPtr, LuaFunction> _pinnedFunctions = [];

	public LuaState(Castella? pool = null)
	{
		if (pool?.Closed == true) throw new ObjectDisposedException(nameof(Castella));
		CastellaPool = pool;
		_lock = pool?.NativeGate ?? new object();
		_ownsState = true;
		lock (_lock)
		{
			_state = NativeBindings.luaL_newstate();
			if (_state == IntPtr.Zero)
				throw new InvalidOperationException("Failed to create LuaState state");
			try { CastellaPool?.RegisterState(_state); if (pool == null) UnpooledGates[_state] = _lock; }
			catch
			{
				NativeBindings.lua_close(_state);
				_state = IntPtr.Zero;
				throw;
			}
		}
	}

	public LuaState(IntPtr state)
	{
		if (state == IntPtr.Zero) throw new ArgumentException("Lua state pointer is null", nameof(state));
		CastellaPool = Castella.ForState(state);
		_lock = CastellaPool?.NativeGate ?? UnpooledGates.GetOrAdd(NativeBindings.lua_mainthread(state), _ => new object());
		_state = state;
		_ownsState = false;
	}

	public static LuaState FromIntPtr(IntPtr state)
	{
		if (state == IntPtr.Zero) throw new ArgumentException("Lua state pointer is null", nameof(state));
		LuaState s = new(state);
		// An errored coroutine still owns a valid stack: traceback inspection and
		// registry-root cleanup must work after lua_resume returns ErrRun. Status
		// is a resumability check, not native lifetime. Reject disposed VMs here;
		// keep ResumeThread's IsAlive guard against resuming an errored coroutine.
		if (!s.IsCastellaValid)
		{
			throw new LuaException("This state is dead");
		}
		return s;
	}

	public static byte[] Compile(string sourceCode)
	{
		/*
		IntPtr optionsPtr = Marshal.AllocHGlobal(Marshal.SizeOf(options));
		Marshal.StructureToPtr(options, optionsPtr, false);
		*/

		IntPtr size = new(Encoding.UTF8.GetByteCount(sourceCode));
		IntPtr bytecodePtr = NativeBindings.luau_compile(sourceCode, size, IntPtr.Zero, out nint outSize);
		if (bytecodePtr == IntPtr.Zero)
		{
			//Marshal.FreeHGlobal(optionsPtr);
			throw new Exception("Error compiling Lua source code");
		}
		try
		{
			byte[] bytecode = GC.AllocateUninitializedArray<byte>(checked((int)outSize));
			Marshal.Copy(bytecodePtr, bytecode, 0, bytecode.Length);
			return bytecode;
		}
		finally
		{
			unsafe
			{
				NativeMemory.Free(bytecodePtr.ToPointer());
			}
		}
	}

	public LuaStatus Load(string name, byte[] compiled)
	{
		lock (_lock)
		{
			if (Loaded)
				throw new Exception("Cannot load when already loaded! Please dispose this VM and create a new one");
			int loadResult = NativeBindings.luau_load(CheckedState, name, compiled, compiled.Length, 0);
			if (loadResult != 0)
			{
				throw new LuaException("Error loading bytecode: " + ToString(-1));
			}
			Loaded = loadResult == 0;
			return (LuaStatus)loadResult;
		}
	}

	public void SetSafeEnv(int index, int value)
	{
		lock (_lock)
			NativeBindings.lua_setsafeenv(CheckedState, index, value);
	}

	public LuaState(LuaState parent, IntPtr thread)
	{
		if (parent == null) throw new ArgumentNullException(nameof(parent));
		if (!parent.IsCastellaValid) throw new ObjectDisposedException(nameof(parent));
		if (thread == IntPtr.Zero) throw new ArgumentException("Lua thread pointer is null", nameof(thread));
		if (!ReferenceEquals(Castella.ForState(thread), parent.CastellaPool))
			throw new InvalidOperationException("Lua thread belongs to another Castella pool");
		CastellaPool = parent.CastellaPool;
		_lock = parent._lock;
		_state = thread;
		_parent = parent;
		_ownsState = false;
	}

	public void OpenLibs()
	{
		lock (_lock)
			NativeBindings.luaL_openlibs(CheckedState);
	}

	/// <summary>
	/// Converts the acceptable index idx into an equivalent absolute index (that is, one that does not depend on the stack top). 
	/// </summary>
	/// <param name="index"></param>
	/// <returns></returns>
	public int AbsIndex(int index)
	{
		if (index > 0 || index < LuaState.LUA_REGISTRYINDEX)
		{
			return index;
		}
		return GetTop() + index + 1;
	}

	public static int UpValIndex(int index) => LUA_GLOBALSINDEX - index;

	/// <summary>
	/// Pushes an integer with value n onto the stack. 
	/// </summary>
	/// <param name="n"></param>
	public void PushInteger(long n)
	{
		lock (_lock)
			NativeBindings.lua_pushinteger(CheckedState, n);
	}

	public bool Next(int index)
	{
		lock (_lock)
			return NativeBindings.lua_next(CheckedState, index) != 0;
	}

	public int ObjLen(int idx)
	{
		lock (_lock)
			return (int)NativeBindings.lua_objlen(CheckedState, idx);
	}

	public int RawGet(int index)
	{
		lock (_lock)
			return NativeBindings.lua_rawget(CheckedState, index);
	}

	public void RawGetInteger(int index, int n)
	{
		lock (_lock)
			NativeBindings.lua_rawgeti(CheckedState, index, n);
	}

	public void RawSetInteger(int index, long i)
	{
		lock (_lock)
			NativeBindings.lua_rawseti(CheckedState, index, i);
	}

	public void RawSet(int index)
	{
		lock (_lock)
			NativeBindings.lua_rawset(CheckedState, index);
	}

	public void Insert(int index)
	{
		lock (_lock)
			NativeBindings.lua_insert(CheckedState, index);
	}

	public int Ref()
	{
		lock (_lock)
		{
			int refID = NativeBindings.lua_ref(CheckedState, GetTop());
			Pop(1);
			try { CastellaPool?.AddedReference(refID); }
			catch { NativeBindings.lua_unref(CheckedState, refID); throw; }
			return refID;
		}
	}

	public void GetRef(int reference)
	{
		RawGetInteger(LUA_REGISTRYINDEX, reference);
	}

	public void Unref(int reference)
	{
		lock (_lock) {
			NativeBindings.lua_unref(CheckedState, reference);
			CastellaPool?.RemovedReference(reference);
		}
	}

	public long ReferenceToken(int reference) => CastellaPool?.ReferenceToken(reference) ?? 0;

	public int GarbageCollector(LuaGC what, int data)
	{
		if (CastellaPool != null && (what == LuaGC.Step || what == LuaGC.Collect)) { CastellaPool.RequestCollection(what); return 0; }
		return CollectNow(what, data);
	}

	internal int CollectNow(LuaGC what, int data)
	{
		lock (_lock)
			return NativeBindings.lua_gc(CheckedState, (int)what, data);
	}

	public int GetTop()
	{
		lock (_lock)
			return NativeBindings.lua_gettop(CheckedState);
	}

	public void SetTop(int index)
	{
		lock (_lock)
			NativeBindings.lua_settop(CheckedState, index);
	}

	public void Pop(int n)
	{
		lock (_lock)
			NativeBindings.lua_settop(CheckedState, -n - 1);
	}

	public void PushValue(int index)
	{
		lock (_lock)
			NativeBindings.lua_pushvalue(CheckedState, index);
	}

	public void SetTable(int index)
	{
		lock (_lock)
			NativeBindings.lua_settable(CheckedState, index);
	}

	public LuaType Type(int index)
	{
		lock (_lock)
			return (LuaType)NativeBindings.lua_type(CheckedState, index);
	}

	public string TypeName(int index)
	{
		lock (_lock)
		{
			int type = NativeBindings.lua_type(CheckedState, index);
			IntPtr namePtr = NativeBindings.lua_typename(CheckedState, type);
			return Marshal.PtrToStringAnsi(namePtr) ?? "unknown";
		}
	}

	// Native typeof reads type metadata without executing a Lua call or entering
	// another owner-thread collector fence. The worker batch already owns its fence.
	internal string TypeOfName(int index)
	{
		lock (_lock)
			return Marshal.PtrToStringUTF8(NativeBindings.luaL_typename(CheckedState, index)) ?? "unknown";
	}

	public bool IsString(int index) => Type(index) == LuaType.String;

	public bool IsNumber(int index) => Type(index) == LuaType.Number;

	public bool IsBoolean(int index) => Type(index) == LuaType.Boolean;

	public bool IsFunction(int index) => Type(index) == LuaType.Function;

	public bool IsNil(int index) => Type(index) == LuaType.Nil;

	public bool IsThread(int index) => Type(index) == LuaType.Thread;

	public bool IsBuffer(int index) => Type(index) == LuaType.Buffer;

	/// <summary>
	/// Converts the string or number at the index to a string.
	/// </summary>
	/// <returns>
	/// string on success and null on failure.
	/// </returns>
	/// <remarks>
	/// If the value on the stack is a number, it is coerced to a string value,
	/// changing the value at the index.
	/// </remarks>
	public string? ToString(int index)
	{
		lock (_lock)
		{
			IntPtr str = NativeBindings.lua_tolstring(CheckedState, index, out IntPtr length);
			return str != IntPtr.Zero ? Marshal.PtrToStringUTF8(str, checked((int)length)) : null;
		}
	}

	// Durable JSON must reject malformed Lua byte strings before replacement
	// decoding can silently alter a saved key or value. Other Lua APIs keep
	// their existing binary-string behavior.
	public string? ToStringStrictUtf8(int index)
	{
		lock (_lock)
		{
			IntPtr str = NativeBindings.lua_tolstring(CheckedState, index, out IntPtr length);
			if (str == IntPtr.Zero) return null;
			byte[] bytes = new byte[checked((int)length)];
			Marshal.Copy(str, bytes, 0, bytes.Length);
			return new UTF8Encoding(false, true).GetString(bytes);
		}
	}

	/// <summary>
	/// Converts the value at the index into a string that is placed on top of
	/// the stack (original is kept on the stack).
	/// </summary>
	/// <remarks>
	/// This conversion supports the __tostring metamethod of the value.
	/// </remarks>
	public string? LauxToString(int index)
	{
		lock (_lock)
		{
			IntPtr str = NativeBindings.luaL_tolstring(CheckedState, index, out IntPtr length);
			return str != IntPtr.Zero ? Marshal.PtrToStringUTF8(str, checked((int)length)) : null;
		}
	}

	public long ToInteger(int index)
	{
		lock (_lock)
			return NativeBindings.lua_tointegerx(CheckedState, index, out int _);
	}

	/// <summary>
	/// Converts the LuaState value at the given index to the signed integral type lua_Integer. The LuaState value must be an integer, or a number or string convertible to an integer (see §3.4.3); otherwise, lua_tointegerx returns 0. 
	/// </summary>
	/// <param name="index"></param>
	/// <returns></returns>
	public long? ToIntegerX(int index)
	{
		lock (_lock)
		{
			long value = NativeBindings.lua_tointegerx(CheckedState, index, out int isInteger);
			if (isInteger != 0)
				return value;
			return null;
		}
	}

	/// <summary>
	/// Call metamethod of current metatable
	/// </summary>
	/// <param name="obj"></param>
	/// <param name="name"></param>
	/// <returns></returns>

	public bool CallMetamethod(int obj, string name)
	{
		lock (_lock)
		{
			if (obj < 0)
			{
				obj = GetTop() + obj + 1;
			}

			if (GetMetaTable(obj) == LuaType.Nil)
			{
				return false;
			}

			PushString(name);
			RawGet(-2);

			if (!IsFunction(-1))
			{
				Pop(2);
				return false;
			}

			PushValue(obj);

			try
			{
				Call(1, 1);
			}
			catch (Exception ex)
			{
				GD.PushError(ex.InnerException ?? ex);
				throw;
			}

			return true;
		}
	}

	public double ToNumber(int index)
	{
		lock (_lock)
			return NativeBindings.lua_tonumberx(CheckedState, index, out _);
	}

	public bool ToBoolean(int index)
	{
		lock (_lock)
			return NativeBindings.lua_toboolean(CheckedState, index) != 0;
	}

	public LuaState ToThread(int index)
	{
		IntPtr state = NativeBindings.lua_tothread(CheckedState, index);
		if (state == _state)
			return this;

		return FromIntPtr(state);
	}

	public IntPtr ToUserData(int index)
	{
		lock (_lock)
			return NativeBindings.lua_touserdata(CheckedState, index);
	}

	public IntPtr ToPointer(int index)
	{
		lock (_lock)
			return NativeBindings.lua_topointer(CheckedState, index);
	}

	public bool IsLightUserData(int index) => Type(index) == LuaType.LightUserData;

	public bool IsUserData(int index) => Type(index) == LuaType.UserData;

	public bool IsTable(int index) => Type(index) == LuaType.Table;

	public void PushNil()
	{
		lock (_lock)
			NativeBindings.lua_pushnil(CheckedState);
	}

	public void PushNumber(double n)
	{
		lock (_lock)
			NativeBindings.lua_pushnumber(CheckedState, n);
	}

	public void PushString(string s)
	{
		PushStringBytes(Encoding.UTF8.GetBytes(s));
	}

	public void PushStringBytes(byte[] bytes)
	{
		lock (_lock)
			NativeBindings.lua_pushlstring(CheckedState, bytes, (UIntPtr)bytes.Length);
	}

	public byte[]? ToStringBytes(int index)
	{
		lock (_lock)
		{
			IntPtr pointer = NativeBindings.lua_tolstring(CheckedState, index, out IntPtr length);
			if (pointer == IntPtr.Zero) return null;
			byte[] bytes = new byte[checked((int)length)];
			if (bytes.Length > 0) Marshal.Copy(pointer, bytes, 0, bytes.Length);
			return bytes;
		}
	}

	public void PushBoolean(bool b)
	{
		lock (_lock)
			NativeBindings.lua_pushboolean(CheckedState, b ? 1 : 0);
	}

	// Preserve the original public CLR signature for retained native callers.
	public void PushCFunction(LuaFunction func, string? name = null, int n = 0)
		=> PushCFunction(func, name, null, n);

	internal void PushCFunction(LuaFunction func, string? name, LuaFunction? parallelCallback, int n = 0)
	{
        if (CastellaPool?.Provider?.ActorOwner != null) func = ParallelLuauScheduler.GuardCallback(func, name, parallelCallback);
		IntPtr userdataPtr = NewUserDataDTor((UIntPtr)IntPtr.Size, FunctionGarbageCollect);
		Marshal.WriteIntPtr(userdataPtr, IntPtr.Zero);

		GCHandle handle = Castella.Allocate(func, "native-function", CastellaPool);
		IntPtr handlePtr = GCHandle.ToIntPtr(handle);
		try
		{
			Marshal.WriteIntPtr(userdataPtr, handlePtr);
			lock (_lock)
			{
				lock (PinGate) _pinnedFunctions[handlePtr] = func;
				NativeBindings.lua_pushcclosurek(CheckedState, func, name, n + 1, null);
			}
		}
		catch
		{
			lock (PinGate) _pinnedFunctions.Remove(handlePtr);
			try { Marshal.WriteIntPtr(userdataPtr, IntPtr.Zero); } catch { }
			Castella.Free(handle);
			throw;
		}
	}

	private static void FunctionGarbageCollect(IntPtr ud)
	{
		IntPtr handlePtr = Marshal.ReadIntPtr(ud);
		if (handlePtr == IntPtr.Zero) return;
		GCHandle handle = GCHandle.FromIntPtr(handlePtr);
		lock (PinGate) _pinnedFunctions.Remove(handlePtr);

		if (handle.IsAllocated)
		{
			Castella.Free(handle);
			Marshal.WriteIntPtr(ud, IntPtr.Zero);
		}
	}

	public bool PushThread()
	{
		lock (_lock)
			return NativeBindings.lua_pushthread(CheckedState) == 1;
	}

	public byte[] ToBuffer(int index,int maximumLength=int.MaxValue)
	{
		lock (_lock)
		{
			int len=BufferLength(index,maximumLength);
			IntPtr ptr = NativeBindings.lua_tobuffer(CheckedState, index, out _);

			if (ptr == IntPtr.Zero)
			{
				return [];
			}
			byte[] managedArray = new byte[len];

			Marshal.Copy(ptr, managedArray, 0, len);

			return managedArray;
		}
	}

	public int BufferLength(int index,int maximumLength=int.MaxValue)
	{
		if(maximumLength<0) throw new ArgumentOutOfRangeException(nameof(maximumLength));
		lock(_lock) {
			IntPtr ptr=NativeBindings.lua_tobuffer(CheckedState,index,out UIntPtr length);
			if(ptr==IntPtr.Zero)return 0;
			ulong bufferLength=length.ToUInt64();
			if(bufferLength>(ulong)maximumLength)throw new ArgumentException("Buffer exceeds its managed copy allowance.");
			return checked((int)bufferLength);
		}
	}

	public void SetGlobal(string name)
	{
		SetField(LUA_GLOBALSINDEX, name);
	}

	public void GetGlobal(string name)
	{
		lock (_lock)
			NativeBindings.lua_getfield(CheckedState, LUA_GLOBALSINDEX, name);
	}

	public void GetTable(int index)
	{
		lock (_lock)
			NativeBindings.lua_gettable(CheckedState, index);
	}

	public LuaType GetMetaTable(int index)
	{
		lock (_lock)
			return (LuaType)NativeBindings.lua_getmetatable(CheckedState, index);
	}

	public void Register(string name, LuaFunction func)
	{
		PushCFunction(func, name);
		SetGlobal(name);
	}

	public void NewTable()
	{
		lock (_lock)
			NativeBindings.lua_createtable(CheckedState, 0, 0);
	}

	public void SetField(int index, string key)
	{
		lock (_lock)
			NativeBindings.lua_setfield(CheckedState, index, key);
	}

	public void GetField(int index, string key)
	{
		lock (_lock)
			NativeBindings.lua_getfield(CheckedState, index, key);
	}

	public void PushLightUserData(IntPtr ptr)
	{
		lock (_lock)
			NativeBindings.lua_pushlightuserdatatagged(CheckedState, ptr, 0);
	}

	public void PushObject<T>(T obj)
	{
		if (obj == null)
		{
			PushNil();
			return;
		}

		IntPtr userdataPtr = NewUserDataDTor((UIntPtr)IntPtr.Size, ManagedObjectGarbageCollect);
		Marshal.WriteIntPtr(userdataPtr, IntPtr.Zero);
		GCHandle handle = Castella.Allocate(obj!, "native-object", CastellaPool);
		IntPtr handlePtr = GCHandle.ToIntPtr(handle);
		try
		{
			Marshal.WriteIntPtr(userdataPtr, handlePtr);
		}
		catch
		{
			Castella.Free(handle);
			throw;
		}
	}

	private static void ManagedObjectGarbageCollect(IntPtr ud)
	{
		IntPtr handlePtr = Marshal.ReadIntPtr(ud);
		if (handlePtr == IntPtr.Zero) return;

		GCHandle handle = GCHandle.FromIntPtr(handlePtr);
		if (handle.IsAllocated) { Castella.Free(handle); Marshal.WriteIntPtr(ud, IntPtr.Zero); }
	}

	public object? ToObject(int index)
	{
		if (IsNil(index) || !IsUserData(index))
			return null;

		IntPtr userdata = ToUserData(index);
		if (userdata == IntPtr.Zero)
			return null;
		IntPtr data = Marshal.ReadIntPtr(userdata);
		if (data == IntPtr.Zero)
			return null;

		var handle = GCHandle.FromIntPtr(data);
		if (!handle.IsAllocated)
			return null;

		return handle.Target;
	}

	public T? ToObject<T>(int index, bool freeGCHandle = true)
	{
		if (IsNil(index) || !IsUserData(index))
			return default;

		IntPtr userdata = ToUserData(index);
		if (userdata == IntPtr.Zero)
			return default;
		IntPtr data = Marshal.ReadIntPtr(userdata);
		if (data == IntPtr.Zero)
			return default;

		var handle = GCHandle.FromIntPtr(data);
		if (!handle.IsAllocated)
			return default;

		T? reference = (T?)handle.Target;

		if (freeGCHandle)
		{
			Castella.Free(handle);
			Marshal.WriteIntPtr(userdata, IntPtr.Zero);
		}

		return reference;
	}

	public void PushBuffer(byte[] buffer)
	{
		if (buffer == null)
		{
			PushNil();
			return;
		}

		lock (_lock)
		{
			IntPtr bufferPtr = NativeBindings.lua_newbuffer(CheckedState, (UIntPtr)buffer.Length);

			if (bufferPtr == IntPtr.Zero)
			{
				throw new OutOfMemoryException("Lua failed to allocate the buffer.");
			}

			Marshal.Copy(buffer, 0, bufferPtr, buffer.Length);
		}
	}

	public void SetMetaTable(int objIndex)
	{
		lock (_lock)
			NativeBindings.lua_setmetatable(CheckedState, objIndex);
	}

	public LuaState NewThread()
	{
		lock (_lock)
		{
			if (NativeBindings.lua_checkstack(CheckedState, 1) == 0)
				throw new InvalidOperationException("Lua stack limit: unable to create new thread");

			IntPtr thread = NativeBindings.lua_newthread(CheckedState);
			return new LuaState(this, thread);
		}
	}

	public void Sandbox()
	{
		lock (_lock)
			NativeBindings.luaL_sandbox(CheckedState);
	}

	public void SandboxGlobals()
	{
		lock (_lock)
		{
			NewTable();

			NewTable();
			PushValue(LuaState.LUA_GLOBALSINDEX);
			SetField(-2, "__index");
			SetReadOnly(-1, true);
			SetMetaTable(-2);

			Replace(LuaState.LUA_GLOBALSINDEX);
		}
	}

	public string? GetNameCallAtom()
	{
		lock (_lock)
		{
			IntPtr ptr = NativeBindings.lua_namecallatom(CheckedState, out int len);
			if (ptr == IntPtr.Zero) return null;
			if (len < 0) { return Marshal.PtrToStringAnsi(ptr); }
			return Marshal.PtrToStringAnsi(ptr, len);
		}
	}

	public void XMove(LuaState to, int n)
	{
		if (to == null) throw new ArgumentNullException(nameof(to));
		lock (_lock)
		{
			IntPtr source = CheckedState;
			IntPtr destination = to.CheckedState;
			if (n < 0 || n > NativeBindings.lua_gettop(source))
				throw new ArgumentOutOfRangeException(nameof(n), "Move count must fit the source stack");
			if (!SharesNativeVm(to, source, destination))
				throw new ArgumentException("Lua values can only move between threads in the same VM", nameof(to));
			NativeBindings.lua_xmove(source, destination, n);
		}
	}

	public LuaStatus Resume(LuaState? from = null, int narg = 0)
	{
		lock (_lock)
		{
			IntPtr state = CheckedState;
			if (narg < 0 || narg > NativeBindings.lua_gettop(state))
				throw new ArgumentOutOfRangeException(nameof(narg), "Resume argument count must fit the coroutine stack");
			if (from == null) return (LuaStatus)NativeBindings.lua_resume(state, IntPtr.Zero, narg);
			IntPtr fromState = from.CheckedState;
			if (fromState == state)
				throw new ArgumentException("A coroutine cannot resume itself", nameof(from));
			if (!SharesNativeVm(from, state, fromState))
				throw new ArgumentException("A coroutine can only resume from a thread in the same VM", nameof(from));
			return (LuaStatus)NativeBindings.lua_resume(state, fromState, narg);
		}
	}

	private bool SharesNativeVm(LuaState other, IntPtr state, IntPtr otherState)
		=> CastellaPool != null && ReferenceEquals(CastellaPool, other.CastellaPool)
			|| NativeBindings.lua_mainthread(state) == NativeBindings.lua_mainthread(otherState);

	public LuaStatus Status()
	{
		lock (_lock)
			return (LuaStatus)NativeBindings.lua_status(CheckedState);
	}

	public void ResetThread()
	{
		lock (_lock) NativeBindings.lua_resetthread(CheckedState);
	}

	public int CoroutineStatus(LuaState observer)
	{
		lock (_lock) return NativeBindings.lua_costatus(observer.CheckedState, CheckedState);
	}

	public bool IsThreadReset()
	{
		lock (_lock)
			return NativeBindings.lua_isthreadreset(CheckedState) != 0;
	}

	public bool IsYieldable()
	{
		lock (_lock)
			return NativeBindings.lua_isyieldable(CheckedState) != 0;
	}

	public int Yield(int nresults)
	{
		lock (_lock)
			return NativeBindings.lua_yield(CheckedState, nresults);
	}

	public int Error(string value, params object[] v)
	{
		string message = v.Length > 0 ? string.Format(value, v) : value;
		// luaL_error unwinds to the native protected frame and never returns
		// through this managed callback. An extra Monitor.Enter here would leak
		// its recursion count and strand the heap on the worker thread forever.
		// Resume/Call/Load already hold the heap gate around native execution.
		if (!System.Threading.Monitor.IsEntered(_lock))
			throw new InvalidOperationException("Lua errors require an active native VM execution");
		// Message text may contain user-controlled '%' characters. Never pass
		// it as the format string of the variadic luaL_error API.
		NativeBindings.luaL_where(CheckedState, 1);
		PushString(message);
		NativeBindings.lua_concat(CheckedState, 2);
		return NativeBindings.lua_error(CheckedState);
	}

	public void PushLightUserdataTagged(IntPtr p, int tag = 0)
	{
		lock (_lock)
			NativeBindings.lua_pushlightuserdatatagged(CheckedState, p, tag);
	}

	public IntPtr NewUserDataTagged(UIntPtr size, int tag)
	{
		lock (_lock)
			return NativeBindings.lua_newuserdatatagged(CheckedState, size, tag);
	}

	public IntPtr NewUserDataDTor(UIntPtr size, LuaUserdataDestructor dtor)
	{
		lock (_lock)
		{
			CastellaPool?.BeforeUserdataAllocation(this);
			lock (PinGate)
			if (!_pinnedDestructors.ContainsKey(dtor))
			{
				_pinnedDestructors[dtor] = GCHandle.Alloc(dtor);
			}
			return NativeBindings.lua_newuserdatadtor(CheckedState, size, dtor);
		}
	}

	public bool NewMetaTable(string name)
	{
		lock (_lock)
			return NativeBindings.luaL_newmetatable(CheckedState, name) != 0;
	}

	public string? DebugTrace()
	{
		lock (_lock)
		{
			IntPtr ptr = NativeBindings.lua_debugtrace(CheckedState);
			return ptr != IntPtr.Zero ? Marshal.PtrToStringUTF8(ptr) : null;
		}
	}

	/// <summary>
	/// Does the equivalent of t[p] = v, where t is the table at the given index, p is encoded as a light userdata, and v is the value at the top of the stack. 
	/// </summary>
	/// <param name="index"></param>
	/// <param name="obj"></param>
	public void RawSetPointer(int index, IntPtr obj)
	{
		lock (_lock)
			NativeBindings.lua_rawsetp(CheckedState, index, obj);
	}

	/// <summary>
	/// Pushes onto the stack the value t[k], where t is the table at the given index and k is the pointer p represented as a light userdata. The access is raw; that is, it does not invoke the __index metamethod. 
	/// </summary>
	/// <param name="index"></param>
	/// <param name="obj"></param>
	/// <returns>Returns the type of the pushed value. </returns>
	public LuaType RawGetPointer(int index, IntPtr obj)
	{
		lock (_lock)
			return (LuaType)NativeBindings.lua_rawgetp(CheckedState, index, obj);
	}

	public void SetThreadData(IntPtr data)
	{
		lock (_lock)
			{ NativeBindings.lua_setthreaddata(CheckedState, data); CastellaPool?.SetThreadData(_state, data); }
	}

	public IntPtr GetThreadData()
	{
		lock (_lock)
			return NativeBindings.lua_getthreaddata(CheckedState);
	}

	public void Getfenv(int idx)
	{
		lock (_lock)
			NativeBindings.lua_getfenv(CheckedState, idx);
	}

	public int Setfenv(int idx)
	{
		lock (_lock)
			return NativeBindings.lua_setfenv(CheckedState, idx);
	}

	public void Replace(int idx)
	{
		lock (_lock)
			NativeBindings.lua_replace(CheckedState, idx);
	}

	public void Remove(int idx)
	{
		lock (_lock)
			NativeBindings.lua_remove(CheckedState, idx);
	}

	public void SetReadOnly(int idx, bool to)
	{
		lock (_lock)
			NativeBindings.lua_setreadonly(CheckedState, idx, to ? 1 : 0);
	}

	public void Call(int nargs, int nresults)
	{
		var castellaPool = CastellaPool;
		if (castellaPool != null)
		{
			using var execution = castellaPool.Root.EnterExecution();
			CallNative(nargs, nresults);
			return;
		}
		CallNative(nargs, nresults);
	}

	private void CallNative(int nargs, int nresults)
	{
		lock (_lock)
		{
			if (NativeBindings.lua_pcall(CheckedState, nargs, nresults, 0) != (int)LuaStatus.OK)
			{
				string? error = ToString(-1);
				Pop(1);
				throw new LuaException($"Call error: {error}");
			}
		}
	}

	public void Dispose()
	{
		lock (_lock)
		{
			if (!_disposed && _state != IntPtr.Zero)
			{
				IntPtr state = _state;
				bool nativeAlreadyClosed = CastellaPool?.Closed == true;
				if (_ownsState && !nativeAlreadyClosed && CastellaPool?.Authority.IsExecuting == true)
				{
					// Scheduling can fail (for example, an exhausted ownership budget),
					// so leave the wrapper valid until the close obligation is recorded.
					CastellaPool.DeferNativeClose(state);
					_state = IntPtr.Zero;
					_disposed = true;
				}
				else
				{
					// lua_close runs finalizers that can re-enter managed callbacks. Mark
					// this wrapper dead first so reentrant Dispose cannot close the VM twice.
					_state = IntPtr.Zero;
					_disposed = true;
					if (_ownsState && !nativeAlreadyClosed)
					{
						try { NativeBindings.lua_close(state); }
						finally { CastellaPool?.NativeClosed(); UnpooledGates.TryRemove(state, out _); }
					}
				}
			}
		}
		GC.SuppressFinalize(this);
	}

	public class LuaException(string message) : Exception(message)
	{
	}
}
