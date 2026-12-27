(function () {
	'use strict';

	var __spawnjsBundleUrl = (typeof document !== 'undefined' && document.currentScript ? document.currentScript.src : typeof self !== 'undefined' && self.location ? self.location.href : typeof location !== 'undefined' ? location.href : '');


	function _mergeNamespaces(n, m) {
		m.forEach(function (e) {
			e && typeof e !== 'string' && !Array.isArray(e) && Object.keys(e).forEach(function (k) {
				if (k !== 'default' && !(k in n)) {
					var d = Object.getOwnPropertyDescriptor(e, k);
					Object.defineProperty(n, k, d.get ? d : {
						enumerable: true,
						get: function () { return e[k]; }
					});
				}
			});
		});
		return Object.freeze(n);
	}

	function getDefaultExportFromCjs (x) {
		return x && x.__esModule && Object.prototype.hasOwnProperty.call(x, 'default') ? x['default'] : x;
	}

	var spawndev_spawnjs_webworkers_eventHolder = {};

	var hasRequiredSpawndev_spawnjs_webworkers_eventHolder;

	function requireSpawndev_spawnjs_webworkers_eventHolder () {
		if (hasRequiredSpawndev_spawnjs_webworkers_eventHolder) return spawndev_spawnjs_webworkers_eventHolder;
		hasRequiredSpawndev_spawnjs_webworkers_eventHolder = 1;
		// Holds events that happen while Blazor WASM is loading

		(function () {
		    // Optional verbose logger. Silent unless globalThis.spawnjsVerbose is truthy.
		    // (Previously this file referenced an undefined `consoleLog`, which threw a
		    // ReferenceError the moment an event was actually missed - breaking the hold.)
		    function consoleLog() {
		        if (!globalThis.spawnjsVerbose) return;
		        console.log.apply(console, arguments);
		    }
		    var globalThisTypeName = globalThis.constructor?.name;
		    if (globalThisTypeName == 'SharedWorkerGlobalScope') {
		        // important for SharedWorker
		        // catch any incoming connections that happen while .Net is loading
		        let _missedConnections = [];
		        globalThis.takeOverOnConnectEvent = function (newConnectFunction) {
		            var tmp = _missedConnections;
		            _missedConnections = [];
		            globalThis.onconnect = newConnectFunction;
		            return tmp;
		        };
		        globalThis.onconnect = function (e) {
		            _missedConnections.push(e.ports[0]);
		        };
		    } else if (globalThisTypeName == 'ServiceWorkerGlobalScope') {
		        // Blazor's service worker asset manifest (ServiceWorkerConfig.ImportServiceWorkerAssets adds the
		        // importServiceWorkerAssets query parameter to the worker URL). The legacy worker script imported it; the
		        // classic/module bundle did not, so ServiceWorkerEventHandler.AssetsManifest was always null for bundle apps.
		        // importScripts is only allowed in a classic worker and only during this first synchronous evaluation.
		        try {
		            var assetsParam = new URL(globalThis.location.href).searchParams.get('importServiceWorkerAssets');
		            if (assetsParam) {
		                var manifestUrl = assetsParam.indexOf('.js') !== -1 ? assetsParam : 'service-worker-assets.js';
		                importScripts(new URL(manifestUrl, globalThis.location.href).href);
		            }
		        } catch (err) {
		            console.error('SpawnJS.WebWorkers: could not import the service worker asset manifest (a module service worker cannot importScripts; use a classic one):', err);
		        }
		        var isExtensionScope = globalThis.location?.href && globalThis.location.href.indexOf('-extension://') !== -1;
		        if (!isExtensionScope) {
		            // .Net Wasm startup is async. This holds the synchronously fired ewvents for so they are available when .Net Wasm starts
		            // !isBackgroundExtensionScript is used to prevent this from attaching events when i na browser extension service worker because it will
		            // cause script suspend/resume to fail withotu ANY error.
		            let holdEvents = true;
		            let missedServiceWorkerEvents = [];
		            function handleMissedEvent(e) {
		                if (!holdEvents) return;
		                consoleLog('ServiceWorker missed event:', e.type, e);
		                if (e.respondWith) {
		                    // fetch and canmakepayment ExtendableEvents use respondWith
		                    var responsePromise = new Promise(function (resolve, reject) {
		                        e.responseResolve = resolve;
		                        e.responseReject = reject;
		                    });
		                    e.respondWith(responsePromise);
		                } else if (e.waitUntil) {
		                    // all other ExtendableEvents use waitUntil
		                    var waitUntilPromise = new Promise(function (resolve, reject) {
		                        e.waitResolve = resolve;
		                        e.waitReject = reject;
		                    });
		                    e.waitUntil(waitUntilPromise);
		                }
		                missedServiceWorkerEvents.push(e);
		            }
		            globalThis.addEventListener('activate', handleMissedEvent);
		            globalThis.addEventListener('backgroundfetchabort', handleMissedEvent);
		            globalThis.addEventListener('backgroundfetchclick', handleMissedEvent);
		            globalThis.addEventListener('backgroundfetchfail', handleMissedEvent);
		            globalThis.addEventListener('backgroundfetchsuccess', handleMissedEvent);
		            globalThis.addEventListener('canmakepayment', handleMissedEvent);
		            globalThis.addEventListener('contentdelete', handleMissedEvent);
		            globalThis.addEventListener('cookiechange', handleMissedEvent);
		            globalThis.addEventListener('fetch', handleMissedEvent);
		            globalThis.addEventListener('install', handleMissedEvent);
		            globalThis.addEventListener('message', handleMissedEvent);
		            globalThis.addEventListener('messageerror', handleMissedEvent);
		            globalThis.addEventListener('notificationclick', handleMissedEvent);
		            globalThis.addEventListener('notificationclose', handleMissedEvent);
		            globalThis.addEventListener('paymentrequest', handleMissedEvent);
		            globalThis.addEventListener('periodicsync', handleMissedEvent);
		            globalThis.addEventListener('push', handleMissedEvent);
		            globalThis.addEventListener('pushsubscriptionchange', handleMissedEvent);
		            globalThis.addEventListener('sync', handleMissedEvent);
		            // This method will be called by Blazor WASM when it starts up to collect missed events and handle them
		            globalThis.GetMissedServiceWorkerEvents = function () {
		                holdEvents = false;
		                var ret = missedServiceWorkerEvents;
		                missedServiceWorkerEvents = [];
		                return ret;
		            };
		            // Called by the bundle loader when .Net cannot start in this worker (e.g. offline with nothing cached):
		            // without it, every held fetch - including the page's own navigation - would wait forever. Fetches go to
		            // the network (and fail normally when offline); other events complete.
		            globalThis.ReleaseMissedServiceWorkerEvents = function (reason) {
		                holdEvents = false;
		                var held = missedServiceWorkerEvents;
		                missedServiceWorkerEvents = [];
		                console.error('SpawnJS.WebWorkers: .Net did not start in the service worker; releasing ' + held.length + ' held event(s):', reason);
		                for (var i = 0; i < held.length; i++) {
		                    var e = held[i];
		                    try {
		                        if (e.responseResolve) e.responseResolve(e.type === 'fetch' ? fetch(e.request) : undefined);
		                        else if (e.waitResolve) e.waitResolve();
		                    } catch (err) { /* the event is already settled */ }
		                }
		            };
		        }
		    }
		})();
		return spawndev_spawnjs_webworkers_eventHolder;
	}

	requireSpawndev_spawnjs_webworkers_eventHolder();

	//! Licensed to the .NET Foundation under one or more agreements.
	//! The .NET Foundation licenses this file to you under the MIT license.
	var e$1="10.0.16",t$1="Release",n$1=false;const r$1=[[true,"mono_wasm_register_root","number",["number","number","string"]],[true,"mono_wasm_deregister_root",null,["number"]],[true,"mono_wasm_string_get_data_ref",null,["number","number","number","number"]],[true,"mono_wasm_set_is_debugger_attached","void",["bool"]],[true,"mono_wasm_send_dbg_command","bool",["number","number","number","number","number"]],[true,"mono_wasm_send_dbg_command_with_parms","bool",["number","number","number","number","number","number","string"]],[true,"mono_wasm_setenv",null,["string","string"]],[true,"mono_wasm_parse_runtime_options",null,["number","number"]],[true,"mono_wasm_strdup","number",["string"]],[true,"mono_background_exec",null,[]],[true,"mono_wasm_ds_exec",null,[]],[true,"mono_wasm_execute_timer",null,[]],[true,"mono_wasm_load_icu_data","number",["number"]],[false,"mono_wasm_add_assembly","number",["string","number","number"]],[true,"mono_wasm_add_satellite_assembly","void",["string","string","number","number"]],[false,"mono_wasm_load_runtime",null,["number","number","number","number"]],[true,"mono_wasm_change_debugger_log_level","void",["number"]],[true,"mono_wasm_assembly_load","number",["string"]],[true,"mono_wasm_assembly_find_class","number",["number","string","string"]],[true,"mono_wasm_assembly_find_method","number",["number","string","number"]],[true,"mono_wasm_string_from_utf16_ref","void",["number","number","number"]],[true,"mono_wasm_intern_string_ref","void",["number"]],[false,"mono_wasm_exit","void",["number"]],[true,"mono_wasm_getenv","number",["string"]],[true,"mono_wasm_set_main_args","void",["number","number"]],[()=>!ct$1.emscriptenBuildOptions.enableAotProfiler,"mono_wasm_profiler_init_aot","void",["string"]],[()=>!ct$1.emscriptenBuildOptions.enableDevToolsProfiler,"mono_wasm_profiler_init_browser_devtools","void",["string"]],[()=>!ct$1.emscriptenBuildOptions.enableLogProfiler,"mono_wasm_profiler_init_log","void",["string"]],[false,"mono_wasm_exec_regression","number",["number","string"]],[false,"mono_wasm_invoke_jsexport","void",["number","number"]],[true,"mono_wasm_write_managed_pointer_unsafe","void",["number","number"]],[true,"mono_wasm_copy_managed_pointer","void",["number","number"]],[true,"mono_wasm_i52_to_f64","number",["number","number"]],[true,"mono_wasm_u52_to_f64","number",["number","number"]],[true,"mono_wasm_f64_to_i52","number",["number","number"]],[true,"mono_wasm_f64_to_u52","number",["number","number"]],[true,"mono_wasm_method_get_name","number",["number"]],[true,"mono_wasm_method_get_name_ex","number",["number"]],[true,"mono_wasm_method_get_full_name","number",["number"]],[true,"mono_wasm_gc_lock","void",[]],[true,"mono_wasm_gc_unlock","void",[]],[true,"mono_wasm_get_i32_unaligned","number",["number"]],[true,"mono_wasm_get_f32_unaligned","number",["number"]],[true,"mono_wasm_get_f64_unaligned","number",["number"]],[true,"mono_wasm_read_as_bool_or_null_unsafe","number",["number"]],[true,"mono_jiterp_trace_bailout","void",["number"]],[true,"mono_jiterp_get_trace_bailout_count","number",["number"]],[true,"mono_jiterp_value_copy","void",["number","number","number"]],[true,"mono_jiterp_get_member_offset","number",["number"]],[true,"mono_jiterp_encode_leb52","number",["number","number","number"]],[true,"mono_jiterp_encode_leb64_ref","number",["number","number","number"]],[true,"mono_jiterp_encode_leb_signed_boundary","number",["number","number","number"]],[true,"mono_jiterp_write_number_unaligned","void",["number","number","number"]],[true,"mono_jiterp_type_is_byref","number",["number"]],[true,"mono_jiterp_get_size_of_stackval","number",[]],[true,"mono_jiterp_parse_option","number",["string"]],[true,"mono_jiterp_get_options_as_json","number",[]],[true,"mono_jiterp_get_option_as_int","number",["string"]],[true,"mono_jiterp_get_options_version","number",[]],[true,"mono_jiterp_adjust_abort_count","number",["number","number"]],[true,"mono_jiterp_register_jit_call_thunk","void",["number","number"]],[true,"mono_jiterp_type_get_raw_value_size","number",["number"]],[true,"mono_jiterp_get_signature_has_this","number",["number"]],[true,"mono_jiterp_get_signature_return_type","number",["number"]],[true,"mono_jiterp_get_signature_param_count","number",["number"]],[true,"mono_jiterp_get_signature_params","number",["number"]],[true,"mono_jiterp_type_to_ldind","number",["number"]],[true,"mono_jiterp_type_to_stind","number",["number"]],[true,"mono_jiterp_imethod_to_ftnptr","number",["number"]],[true,"mono_jiterp_debug_count","number",[]],[true,"mono_jiterp_get_trace_hit_count","number",["number"]],[true,"mono_jiterp_get_polling_required_address","number",[]],[true,"mono_jiterp_get_rejected_trace_count","number",[]],[true,"mono_jiterp_boost_back_branch_target","void",["number"]],[true,"mono_jiterp_is_imethod_var_address_taken","number",["number","number"]],[true,"mono_jiterp_get_opcode_value_table_entry","number",["number"]],[true,"mono_jiterp_get_simd_intrinsic","number",["number","number"]],[true,"mono_jiterp_get_simd_opcode","number",["number","number"]],[true,"mono_jiterp_get_arg_offset","number",["number","number","number"]],[true,"mono_jiterp_get_opcode_info","number",["number","number"]],[true,"mono_wasm_is_zero_page_reserved","number",[]],[true,"mono_jiterp_is_special_interface","number",["number"]],[true,"mono_jiterp_initialize_table","void",["number","number","number"]],[true,"mono_jiterp_allocate_table_entry","number",["number"]],[true,"mono_jiterp_get_interp_entry_func","number",["number"]],[true,"mono_jiterp_get_counter","number",["number"]],[true,"mono_jiterp_modify_counter","number",["number","number"]],[true,"mono_jiterp_tlqueue_next","number",["number"]],[true,"mono_jiterp_tlqueue_add","number",["number","number"]],[true,"mono_jiterp_tlqueue_clear","void",["number"]],[true,"mono_jiterp_begin_catch","void",["number"]],[true,"mono_jiterp_end_catch","void",[]],[true,"mono_interp_pgo_load_table","number",["number","number"]],[true,"mono_interp_pgo_save_table","number",["number","number"]],[()=>!ct$1.emscriptenBuildOptions.enableEventPipe&&!ct$1.emscriptenBuildOptions.enableDevToolsProfiler,"mono_jiterp_prof_enter","void",["number","number"]],[()=>!ct$1.emscriptenBuildOptions.enableEventPipe&&!ct$1.emscriptenBuildOptions.enableDevToolsProfiler,"mono_jiterp_prof_samplepoint","void",["number","number"]],[()=>!ct$1.emscriptenBuildOptions.enableEventPipe&&!ct$1.emscriptenBuildOptions.enableDevToolsProfiler,"mono_jiterp_prof_leave","void",["number","number"]]],o$1={},s$1=o$1,a$1=o$1,i$1=["void","number",null];function c$1(e,t,n,r){let o=void 0===r&&i$1.indexOf(t)>=0&&(!n||n.every((e=>i$1.indexOf(e)>=0)))&&Ke$1.wasmExports?Ke$1.wasmExports[e]:void 0;if(o&&n&&o.length!==n.length&&(He$1(`argument count mismatch for cwrap ${e}`),o=void 0),"function"!=typeof o&&(o=Ke$1.cwrap(e,t,n,r)),"function"!=typeof o)throw new Error(`cwrap ${e} not found or not a function`);return o}const l$1=0,p$1=0,u$1=0,d$1=BigInt("9223372036854775807"),f$1=BigInt("-9223372036854775808");function _$1(e){return Ke$1._malloc(e)>>>0}function m$1(e){Ke$1._free(e);}function h$1(e,t,n){if(!Number.isSafeInteger(e))throw new Error(`Assert failed: Value is not an integer: ${e} (${typeof e})`);if(!(e>=t&&e<=n))throw new Error(`Assert failed: Overflow: value ${e} is out of ${t} ${n} range`)}function g$1(e,t){e=oe$1(e,0),K$1().fill(0,e,e+t);}function b$1(e,t){const n=!!t;"number"==typeof t&&h$1(t,0,1),Ke$1.HEAP32[e>>>2]=n?1:0;}function y$1(e,t){const n=!!t;"number"==typeof t&&h$1(t,0,1),Ke$1.HEAPU8[e>>>0]=n?1:0;}function w$1(e,t){h$1(t,0,255),Ke$1.HEAPU8[e>>>0]=t;}function k$1(e,t){h$1(t,0,65535),Ke$1.HEAPU16[e>>>1]=t;}function S$1(e,t){h$1(t,0,4294967295),Ke$1.HEAPU32[e>>>2]=t;}function v$1(e,t){h$1(t,-128,127),Ke$1.HEAP8[e>>>0]=t;}function U$1(e,t){h$1(t,-32768,32767),Ke$1.HEAP16[e>>>1]=t;}function T$1(e,t){h$1(t,-2147483648,2147483647),Ke$1.HEAP32[e>>>2]=t;}function E$1(e){if(0!==e)switch(e){case 1:throw new Error("value was not an integer");case 2:throw new Error("value out of range");default:throw new Error("unknown internal error")}}function x$1(e,t){if(!Number.isSafeInteger(t))throw new Error(`Assert failed: Value is not a safe integer: ${t} (${typeof t})`);E$1(o$1.mono_wasm_f64_to_i52(e,t));}function I$1(e,t){if(!Number.isSafeInteger(t))throw new Error(`Assert failed: Value is not a safe integer: ${t} (${typeof t})`);if(!(t>=0))throw new Error("Assert failed: Can't convert negative Number into UInt64");E$1(o$1.mono_wasm_f64_to_u52(e,t));}function A$1(e,t){if("bigint"!=typeof t)throw new Error(`Assert failed: Value is not an bigint: ${t} (${typeof t})`);if(!(t>=f$1&&t<=d$1))throw new Error(`Assert failed: Overflow: value ${t} is out of ${f$1} ${d$1} range`);Ke$1.HEAP64[e>>>3]=t;}function j$1(e,t){if("number"!=typeof t)throw new Error(`Assert failed: Value is not a Number: ${t} (${typeof t})`);Ke$1.HEAPF32[e>>>2]=t;}function $$1(e,t){if("number"!=typeof t)throw new Error(`Assert failed: Value is not a Number: ${t} (${typeof t})`);Ke$1.HEAPF64[e>>>3]=t;}let L$1=true;function R$1(e){const t=Ke$1.HEAPU32[e>>>2];return t>1&&L$1&&(L$1=false,We$1(`getB32: value at ${e} is not a boolean, but a number: ${t}`)),!!t}function B$1(e){return !!Ke$1.HEAPU8[e>>>0]}function N$1(e){return Ke$1.HEAPU8[e>>>0]}function O$1(e){return Ke$1.HEAPU16[e>>>1]}function C$1(e){return Ke$1.HEAPU32[e>>>2]}function D$1(e,t){return e[t>>>2]}function F$1(e){return o$1.mono_wasm_get_i32_unaligned(e)}function P$1(e){return o$1.mono_wasm_get_i32_unaligned(e)>>>0}function M$1(e){return Ke$1.HEAP8[e>>>0]}function z$1(e){return Ke$1.HEAP16[e>>>1]}function V$1(e){return Ke$1.HEAP32[e>>>2]}function W$1(e){const t=o$1.mono_wasm_i52_to_f64(e,ct$1._i52_error_scratch_buffer);return E$1(V$1(ct$1._i52_error_scratch_buffer)),t}function H$1(e){const t=o$1.mono_wasm_u52_to_f64(e,ct$1._i52_error_scratch_buffer);return E$1(V$1(ct$1._i52_error_scratch_buffer)),t}function q$1(e){return Ke$1.HEAP64[e>>>3]}function G$1(e){return Ke$1.HEAPF32[e>>>2]}function J$1(e){return Ke$1.HEAPF64[e>>>3]}function X$1(){return Ke$1.HEAP8}function Q$1(){return Ke$1.HEAP16}function Y$1(){return Ke$1.HEAP32}function Z$1(){return Ke$1.HEAP64}function K$1(){return Ke$1.HEAPU8}function ee$1(){return Ke$1.HEAPU16}function te$1(){return Ke$1.HEAPU32}function ne$1(){return Ke$1.HEAPF32}function re$1(){return Ke$1.HEAPF64}function oe$1(e,t){return e>>>t}let se$1=false;function ae$1(){if(se$1)throw new Error("GC is already locked");se$1=true;}function ie$1(){if(!se$1)throw new Error("GC is not locked");se$1=false;}const ce$1=8192;let le$1=null,pe$1=null,ue$1=0;const de$1=[],fe$1=[];function _e$1(e,t){if(e<=0)throw new Error("capacity >= 1");const n=4*(e|=0),r=_$1(n);if(r%4!=0)throw new Error("Malloc returned an unaligned offset");return g$1(r,n),new me$1(r,e,true,t)}let me$1 = class me{constructor(e,t,n,r){const s=4*t;this.__offset=e>>>0,this.__offset32=e>>>2,this.__count=t,this.length=t,this.__handle=o$1.mono_wasm_register_root(e,s,r||"noname"),this.__ownsAllocation=n;}_throw_index_out_of_range(){throw new Error("index out of range")}_check_in_range(e){(e>=this.__count||e<0)&&this._throw_index_out_of_range();}get_address(e){return this._check_in_range(e),this.__offset+4*e}get_address_32(e){return this._check_in_range(e),this.__offset32+e}get(e){this._check_in_range(e);const t=this.get_address_32(e);return te$1()[t]}set(e,t){const n=this.get_address(e);return o$1.mono_wasm_write_managed_pointer_unsafe(n,t),t}copy_value_from_address(e,t){const n=this.get_address(e);o$1.mono_wasm_copy_managed_pointer(n,t);}_unsafe_get(e){return te$1()[this.__offset32+e]}_unsafe_set(e,t){const n=this.__offset+e;o$1.mono_wasm_write_managed_pointer_unsafe(n,t);}clear(){this.__offset&&g$1(this.__offset,4*this.__count);}release(){this.__offset&&this.__ownsAllocation&&(o$1.mono_wasm_deregister_root(this.__offset),g$1(this.__offset,4*this.__count),m$1(this.__offset)),this.__handle=this.__offset=this.__count=this.__offset32=0;}toString(){return `[root buffer @${this.get_address(0)}, size ${this.__count} ]`}};let he$1 = class he{constructor(e,t){this.__buffer=e,this.__index=t;}get_address(){return this.__buffer.get_address(this.__index)}get_address_32(){return this.__buffer.get_address_32(this.__index)}get address(){return this.__buffer.get_address(this.__index)}get(){return this.__buffer._unsafe_get(this.__index)}set(e){const t=this.__buffer.get_address(this.__index);return o$1.mono_wasm_write_managed_pointer_unsafe(t,e),e}copy_from(e){const t=e.address,n=this.address;o$1.mono_wasm_copy_managed_pointer(n,t);}copy_to(e){const t=this.address,n=e.address;o$1.mono_wasm_copy_managed_pointer(n,t);}copy_from_address(e){const t=this.address;o$1.mono_wasm_copy_managed_pointer(t,e);}copy_to_address(e){const t=this.address;o$1.mono_wasm_copy_managed_pointer(e,t);}get value(){return this.get()}set value(e){this.set(e);}valueOf(){throw new Error("Implicit conversion of roots to pointers is no longer supported. Use .value or .address as appropriate")}clear(){const e=this.__buffer.get_address_32(this.__index);te$1()[e]=0;}release(){if(!this.__buffer)throw new Error("No buffer");var e;de$1.length>128?(void 0!==(e=this.__index)&&(le$1.set(e,0),pe$1[ue$1]=e,ue$1++),this.__buffer=null,this.__index=0):(this.set(0),de$1.push(this));}toString(){return `[root @${this.address}]`}};let ge$1 = class ge{constructor(e){this.__external_address=0,this.__external_address_32=0,this._set_address(e);}_set_address(e){this.__external_address=e>>>0,this.__external_address_32=e>>>2;}get address(){return this.__external_address}get_address(){return this.__external_address}get_address_32(){return this.__external_address_32}get(){return te$1()[this.__external_address_32]}set(e){return o$1.mono_wasm_write_managed_pointer_unsafe(this.__external_address,e),e}copy_from(e){const t=e.address,n=this.__external_address;o$1.mono_wasm_copy_managed_pointer(n,t);}copy_to(e){const t=this.__external_address,n=e.address;o$1.mono_wasm_copy_managed_pointer(n,t);}copy_from_address(e){const t=this.__external_address;o$1.mono_wasm_copy_managed_pointer(t,e);}copy_to_address(e){const t=this.__external_address;o$1.mono_wasm_copy_managed_pointer(e,t);}get value(){return this.get()}set value(e){this.set(e);}valueOf(){throw new Error("Implicit conversion of roots to pointers is no longer supported. Use .value or .address as appropriate")}clear(){te$1()[this.__external_address>>>2]=0;}release(){fe$1.length<128&&fe$1.push(this);}toString(){return `[external root @${this.address}]`}};const be$1=new Map,ye$1="";let we$1;const ke$1=new Map;let Se$1,ve$1,Ue$1,Te$1,Ee$1,xe$1=0,Ie$1=null,Ae$1=0;function je$1(e){if(void 0===Te$1){const t=Ke$1.lengthBytesUTF8(e),n=new Uint8Array(t);return Ke$1.stringToUTF8Array(e,n,0,t),n}return Te$1.encode(e)}function $e$1(e){const t=Ke$1.lengthBytesUTF8(e)+1,n=_$1(t),r=K$1().subarray(n,n+t);return Ke$1.stringToUTF8Array(e,r,0,t),r[t-1]=0,n}function Le$1(e){const t=K$1(),n=oe$1(e,0);return function(e,t,n){const r=(t=oe$1(t,0))+n;let o=t;for(;e[o]&&!(o>=r);)++o;if(o-t<=16)return Ke$1.UTF8ArrayToString(e,t,n);if(void 0===Ue$1)return Ke$1.UTF8ArrayToString(e,t,n);const s=Fe$1(e,t,o);return Ue$1.decode(s)}(t,n,t.length-n)}function Re$1(e,t){if(e=oe$1(e,0),t=oe$1(t,0),Se$1){const n=Fe$1(K$1(),e,t);return Se$1.decode(n)}return function(e,t){let n="";const r=ee$1();for(let o=e;o<t;o+=2){const e=r[o>>>1];n+=String.fromCharCode(e);}return n}(e,t)}function Be$1(e,t,n){const r=ee$1(),o=n.length;for(let c=0;c<o&&(s=r,a=e,h$1(i=n.charCodeAt(c),0,65535),s[a>>>1]=i,!((e+=2)>=t));c++);var s,a,i;}function Ne$1(e){const t=2*(e.length+1),n=_$1(t);return g$1(n,2*e.length),Be$1(n,n+t,e),n}function Oe$1(e){if(e.value===p$1)return null;const t=we$1+0,n=we$1+4,r=we$1+8;let s;o$1.mono_wasm_string_get_data_ref(e.address,t,n,r);const a=te$1(),i=D$1(a,n),c=D$1(a,t),l=D$1(a,r);if(l&&(s=ke$1.get(e.value)),void 0===s&&(i&&c?(s=Re$1(c,c+i),l&&ke$1.set(e.value,s)):s=ye$1),void 0===s)throw new Error(`internal error when decoding string at location ${e.value}`);return s}function Ce$1(e,t){let n;if("symbol"==typeof e?(n=e.description,"string"!=typeof n&&(n=Symbol.keyFor(e)),"string"!=typeof n&&(n="<unknown Symbol>")):"string"==typeof e&&(n=e),"string"!=typeof n)throw new Error(`Argument to stringToInternedMonoStringRoot must be a string but was ${e}`);if(0===n.length&&xe$1)return void t.set(xe$1);const r=be$1.get(n);r?t.set(r):(De$1(n,t),function(e,t,n){if(!t.value)throw new Error("null pointer passed to _store_string_in_intern_table");Ae$1>=8192&&(Ie$1=null),Ie$1||(Ie$1=_e$1(8192,"interned strings"),Ae$1=0);const r=Ie$1,s=Ae$1++;if(o$1.mono_wasm_intern_string_ref(t.address),!t.value)throw new Error("mono_wasm_intern_string_ref produced a null pointer");be$1.set(e,t.value),ke$1.set(t.value,e),0!==e.length||xe$1||(xe$1=t.value),r.copy_value_from_address(s,t.address);}(n,t));}function De$1(e,t){const n=2*(e.length+1),r=_$1(n);Be$1(r,r+n,e),o$1.mono_wasm_string_from_utf16_ref(r,e.length,t.address),m$1(r);}function Fe$1(e,t,n){return e.buffer,e.subarray(t>>>0,n>>>0)}function Pe$1(e){if(e===p$1)return null;Ee$1.value=e;const t=Oe$1(Ee$1);return Ee$1.value=p$1,t}let Me$1="MONO_WASM: ";function ze$1(e){if(ct$1.diagnosticTracing){const t="function"==typeof e?e():e;console.debug(Me$1+t);}}function Ve$1(e,...t){console.info(Me$1+e,...t);}function We$1(e,...t){console.warn(Me$1+e,...t);}function He$1(e,...t){if(t&&t.length>0&&t[0]&&"object"==typeof t[0]){if(t[0].silent)return;if(t[0].toString)return void console.error(Me$1+e,t[0].toString())}console.error(Me$1+e,...t);}const qe$1=new Map;let Ge$1;const Je$1=[];function Xe$1(e){try{if(Ye$1(),0==qe$1.size)return e;const t=e;for(let n=0;n<Je$1.length;n++){const r=e.replace(new RegExp(Je$1[n],"g"),((e,...t)=>{const n=t.find((e=>"object"==typeof e&&void 0!==e.replaceSection));if(void 0===n)return e;const r=n.funcNum,o=n.replaceSection,s=qe$1.get(Number(r));return void 0===s?e:e.replace(o,`${s} (${o})`)}));if(r!==t)return r}return t}catch(t){return console.debug(`failed to symbolicate: ${t}`),e}}function Qe$1(e){let t;return t="string"==typeof e?e:null==e||void 0===e.stack?(new Error).stack+"":e.stack+"",Xe$1(t)}function Ye$1(){if(!Ge$1)return;Je$1.push(/at (?<replaceSection>[^:()]+:wasm-function\[(?<funcNum>\d+)\]:0x[a-fA-F\d]+)((?![^)a-fA-F\d])|$)/),Je$1.push(/(?:WASM \[[\da-zA-Z]+\], (?<replaceSection>function #(?<funcNum>[\d]+) \(''\)))/),Je$1.push(/(?<replaceSection>[a-z]+:\/\/[^ )]*:wasm-function\[(?<funcNum>\d+)\]:0x[a-fA-F\d]+)/),Je$1.push(/(?<replaceSection><[^ >]+>[.:]wasm-function\[(?<funcNum>[0-9]+)\])/);const e=Ge$1;Ge$1=void 0;try{e.split(/[\r\n]/).forEach((e=>{const t=e.split(/:/);t.length<2||(t[1]=t.splice(1).join(":"),qe$1.set(Number(t[0]),t[1]));})),lt$1.diagnosticTracing&&ze$1(`Loaded ${qe$1.size} symbols`);}catch(e){We$1(`Failed to load symbol map: ${e}`);}}function Ze$1(){return Ye$1(),[...qe$1.values()]}let Ke$1,et$1;const tt$1="object"==typeof process&&"object"==typeof process.versions&&"string"==typeof process.versions.node,nt$1="function"==typeof importScripts,rt$1=nt$1&&"undefined"!=typeof dotnetSidecar,ot$1=nt$1&&!rt$1,st$1="object"==typeof window||nt$1&&!tt$1,at$1=!st$1&&!tt$1;let it$1=null,ct$1=null,lt$1=null,pt=null,ut$1=false;function dt$1(e,t){ct$1.emscriptenBuildOptions=t,e.isPThread,ct$1.quit=e.quit_,ct$1.ExitStatus=e.ExitStatus,ct$1.getMemory=e.getMemory,ct$1.getWasmIndirectFunctionTable=e.getWasmIndirectFunctionTable,ct$1.updateMemoryViews=e.updateMemoryViews;}function ft$1(e){if(ut$1)throw new Error("Runtime module already loaded");ut$1=true,Ke$1=e.module,et$1=e.internal,ct$1=e.runtimeHelpers,lt$1=e.loaderHelpers,pt=e.diagnosticHelpers,it$1=e.api;const t={gitHash:"70751fcf866e05a69b085a8d9e233b5da81aef80",coreAssetsInMemory:_t(),allAssetsInMemory:_t(),dotnetReady:_t(),afterInstantiateWasm:_t(),beforePreInit:_t(),afterPreInit:_t(),afterPreRun:_t(),beforeOnRuntimeInitialized:_t(),afterMonoStarted:_t(),afterDeputyReady:_t(),afterIOStarted:_t(),afterOnRuntimeInitialized:_t(),afterPostRun:_t(),nativeAbort:e=>{throw e||new Error("abort")},nativeExit:e=>{throw new Error("exit:"+e)}};Object.assign(ct$1,t),Object.assign(e.module.config,{}),Object.assign(e.api,{Module:e.module,...e.module}),Object.assign(e.api,{INTERNAL:e.internal});}function _t(e,t){return lt$1.createPromiseController(e,t)}function mt(e,t){if(e)return;const n="Assert failed: "+("function"==typeof t?t():t),r=new Error(n);He$1(n,r),ct$1.nativeAbort(r);}function ht(e,t,n){const r=function(e,t,n){let r,o=0;r=e.length-o;const s={read:function(){if(o>=r)return null;const t=e[o];return o+=1,t}};return Object.defineProperty(s,"eof",{get:function(){return o>=r},configurable:true,enumerable:true}),s}(e);let o="",s=0,a=0,i=0,c=0,l=0,p=0;for(;s=r.read(),a=r.read(),i=r.read(),null!==s;)null===a&&(a=0,l+=1),null===i&&(i=0,l+=1),p=s<<16|a<<8|i,c=(16777215&p)>>18,o+=gt[c],c=(262143&p)>>12,o+=gt[c],l<2&&(c=(4095&p)>>6,o+=gt[c]),2===l?o+="==":1===l?o+="=":(c=63&p,o+=gt[c]);return o}const gt=["A","B","C","D","E","F","G","H","I","J","K","L","M","N","O","P","Q","R","S","T","U","V","W","X","Y","Z","a","b","c","d","e","f","g","h","i","j","k","l","m","n","o","p","q","r","s","t","u","v","w","x","y","z","0","1","2","3","4","5","6","7","8","9","+","/"],bt=new Map;bt.remove=function(e){const t=this.get(e);return this.delete(e),t};let yt,wt,kt,St={},vt=0,Ut=-1;function mono_wasm_fire_debugger_agent_message_with_data_to_pause(e){console.assert(true,`mono_wasm_fire_debugger_agent_message_with_data ${e}`);debugger}function Tt(e){e.length>Ut&&(yt&&m$1(yt),Ut=Math.max(e.length,Ut,256),yt=_$1(Ut));const t=atob(e),n=K$1();for(let e=0;e<t.length;e++)n[yt+e]=t.charCodeAt(e);}function Et(e,t,n,r,s,a,i){Tt(r),o$1.mono_wasm_send_dbg_command_with_parms(e,t,n,yt,s,a,i.toString());const{res_ok:c,res:l}=bt.remove(e);if(!c)throw new Error("Failed on mono_wasm_send_dbg_command_with_parms");return l}function xt(e,t,n,r){Tt(r),o$1.mono_wasm_send_dbg_command(e,t,n,yt,r.length);const{res_ok:s,res:a}=bt.remove(e);if(!s)throw new Error("Failed on mono_wasm_send_dbg_command");return a}function It(){const{res_ok:e,res:t}=bt.remove(0);if(!e)throw new Error("Failed on mono_wasm_get_dbg_command_info");return t}function At(){}function jt(){o$1.mono_wasm_set_is_debugger_attached(false);}function $t(e){o$1.mono_wasm_change_debugger_log_level(e);}function Lt(e,t={}){if("object"!=typeof e)throw new Error(`event must be an object, but got ${JSON.stringify(e)}`);if(void 0===e.eventName)throw new Error(`event.eventName is a required parameter, in event: ${JSON.stringify(e)}`);if("object"!=typeof t)throw new Error(`args must be an object, but got ${JSON.stringify(t)}`);console.debug("mono_wasm_debug_event_raised:aef14bca-5519-4dfe-b35a-f867abc123ae",JSON.stringify(e),JSON.stringify(t));}function Rt(){ -1==ct$1.waitForDebugger&&(ct$1.waitForDebugger=1),o$1.mono_wasm_set_is_debugger_attached(true);}function Bt(e){if(null!=e.arguments&&!Array.isArray(e.arguments))throw new Error(`"arguments" should be an array, but was ${e.arguments}`);const t=e.objectId,n=e.details;let r={};if(t.startsWith("dotnet:cfo_res:")){if(!(t in St))throw new Error(`Unknown object id ${t}`);r=St[t];}else r=function(e,t){if(e.startsWith("dotnet:array:")){let e;if(void 0===t.items)return e=t.map((e=>e.value)),e;if(void 0===t.dimensionsDetails||1===t.dimensionsDetails.length)return e=t.items.map((e=>e.value)),e}const n={};return Object.keys(t).forEach((e=>{const r=t[e];void 0!==r.get?Object.defineProperty(n,r.name,{get:()=>xt(r.get.id,r.get.commandSet,r.get.command,r.get.buffer),set:function(e){return Et(r.set.id,r.set.commandSet,r.set.command,r.set.buffer,r.set.length,r.set.valtype,e),true}}):void 0!==r.set?Object.defineProperty(n,r.name,{get:()=>r.value,set:function(e){return Et(r.set.id,r.set.commandSet,r.set.command,r.set.buffer,r.set.length,r.set.valtype,e),true}}):n[r.name]=r.value;})),n}(t,n);const o=null!=e.arguments?e.arguments.map((e=>JSON.stringify(e.value))):[],s=`const fn = ${e.functionDeclaration}; return fn.apply(proxy, [${o}]);`,a=new Function("proxy",s)(r);if(void 0===a)return {type:"undefined"};if(Object(a)!==a)return "object"==typeof a&&null==a?{type:typeof a,subtype:`${a}`,value:null}:{type:typeof a,description:`${a}`,value:`${a}`};if(e.returnByValue&&null==a.subtype)return {type:"object",value:a};if(Object.getPrototypeOf(a)==Array.prototype){const e=Ot(a);return {type:"object",subtype:"array",className:"Array",description:`Array(${a.length})`,objectId:e}}return void 0!==a.value||void 0!==a.subtype?a:a==r?{type:"object",className:"Object",description:"Object",objectId:t}:{type:"object",className:"Object",description:"Object",objectId:Ot(a)}}function Nt(e,t={}){return function(e,t){if(!(e in St))throw new Error(`Could not find any object with id ${e}`);const n=St[e],r=Object.getOwnPropertyDescriptors(n);t.accessorPropertiesOnly&&Object.keys(r).forEach((e=>{ void 0===r[e].get&&Reflect.deleteProperty(r,e);}));const o=[];return Object.keys(r).forEach((e=>{let t;const n=r[e];t="object"==typeof n.value?Object.assign({name:e},n):void 0!==n.value?{name:e,value:Object.assign({type:typeof n.value,description:""+n.value},n)}:void 0!==n.get?{name:e,get:{className:"Function",description:`get ${e} () {}`,type:"function"}}:{name:e,value:{type:"symbol",value:"<Unknown>",description:"<Unknown>"}},o.push(t);})),{__value_as_json_string__:JSON.stringify(o)}}(`dotnet:cfo_res:${e}`,t)}function Ot(e){const t="dotnet:cfo_res:"+vt++;return St[t]=e,t}function Ct(e){e in St&&delete St[e];}let Dt=false;function Ft(){if(Dt)return globalThis.performance.now()}function Pt(e,t,n){if(Dt&&e){const r=st$1?{start:e}:{startTime:e},o=n?`${t}${n} `:t;globalThis.performance.measure(o,r);}}const Mt=new Map,zt=Symbol("wasm eager_task_handle");function Vt(e,t,n){if(0===t||1===t||2===t||26===t)return;let r,o,s,a;o=no(Dn(e)),s=no(Fn(e)),a=no(Pn(e));const i=Cn(e);r=Wt(i),19===t&&(t=i);const c=Wt(t),l=Dn(e),p=n*An;return e=>c(e+p,l,r,o,s,a)}function Wt(e){if(0===e||1===e)return;const t=Un.get(e);return t&&"function"==typeof t||mt(false,`ERR41: Unknown converter for type ${e}. ${eo}`),t}function Ht(e){return 0==Vn(e)?null:function(e){return e||mt(false,"Null arg"),B$1(e)}(e)}function qt(e){return 0==Vn(e)?null:function(e){return e||mt(false,"Null arg"),N$1(e)}(e)}function Gt(e){return 0==Vn(e)?null:function(e){return e||mt(false,"Null arg"),O$1(e)}(e)}function Jt(e){return 0==Vn(e)?null:function(e){return e||mt(false,"Null arg"),z$1(e)}(e)}function Xt(e){return 0==Vn(e)?null:function(e){return e||mt(false,"Null arg"),V$1(e)}(e)}function Qt(e){return 0==Vn(e)?null:function(e){return e||mt(false,"Null arg"),J$1(e)}(e)}function Yt(e){return 0==Vn(e)?null:function(e){return e||mt(false,"Null arg"),q$1(e)}(e)}function Zt(e){return 0==Vn(e)?null:function(e){return e||mt(false,"Null arg"),G$1(e)}(e)}function Kt(e){return 0==Vn(e)?null:function(e){return e||mt(false,"Null arg"),J$1(e)}(e)}function en(e){return 0==Vn(e)?null:qn(e)}function tn(){return null}function nn(e){return 0===Vn(e)?null:function(e){e||mt(false,"Null arg");const t=J$1(e);return new Date(t)}(e)}function rn(e,t,n,r,o,s){if(0===Vn(e))return null;const a=Kn(e);let i=Gr(a);return null==i&&(i=(e,t,i)=>function(e,t,n,r,o,s,a,i){lt$1.assert_runtime_running();const c=Ke$1.stackSave();try{const c=Ln(6),l=Rn(c,2);if(Hn(l,14),er(l,e),s&&s(Rn(c,3),t),a&&a(Rn(c,4),n),i&&i(Rn(c,5),r),Sn(wn.CallDelegate,c),o)return o(Rn(c,1))}finally{lt$1.is_runtime_running()&&Ke$1.stackRestore(c);}}(a,e,t,i,n,r,o,s),i.dispose=()=>{i.isDisposed||(i.isDisposed=true,Wr(i,a));},i.isDisposed=false,Vr(i,a)),i}class on{constructor(e,t){this.promise=e,this.resolve_or_reject=t;}}function sn(e,t,n){const r=Vn(e);30==r&&mt(false,"Unexpected Task type: TaskPreCreated");const o=ln(e,r,n);if(false!==o)return o;const s=Yn(e),a=pn(n);return function(e,t){gr(),Ir[0-t]=e,Object.isExtensible(e)&&(e[Dr]=t);}(a,s),a.promise}function an(e,t,n){const r=pn(n),o=Mr(r);return Zn(e,o),Hn(e,30),r.promise[zt]=o,r.promise}function cn(e,t,n){const r=Rn(e,1),o=Vn(r);if(30===o)return n;zr(n[zt]);const s=ln(r,o,t);return  false===s&&mt(false,`Expected synchronous result, got: ${o}`),s}function ln(e,t,n){if(0===t)return null;if(29===t)return Promise.reject(dn(e));if(28===t){const t=Wn(e);if(1===t)return Promise.resolve();Hn(e,t),n||(n=Un.get(t)),n||mt(false,`Unknown sub_converter for type ${t}. ${eo}`);const r=n(e);return Promise.resolve(r)}return  false}function pn(e){const{promise:t,promise_control:n}=lt$1.createPromiseController();return new on(t,((t,r,o)=>{if(29===t){const e=dn(o);n.reject(e);}else if(28===t){const t=Vn(o);if(1===t)n.resolve(void 0);else {e||(e=Un.get(t)),e||mt(false,`Unknown sub_converter for type ${t}. ${eo}`);const r=e(o);n.resolve(r);}}else mt(false,`Unexpected type ${t}`);zr(r);}))}function un(e){if(0==Vn(e))return null;{const t=tr(e);try{return Oe$1(t)}finally{t.release();}}}function dn(e){const t=Vn(e);if(0==t)return null;if(27==t)return Pr(Yn(e));const n=Kn(e);let r=Gr(n);if(null==r){const t=un(e);r=new ManagedError(t),Vr(r,n);}return r}function fn(e){if(0==Vn(e))return null;const t=Yn(e),n=Pr(t);return void 0===n&&mt(false,`JS object JSHandle ${t} was not found`),n}function _n(e){const t=Vn(e);if(0==t)return null;if(13==t)return Pr(Yn(e));if(21==t)return hn(e,Wn(e));if(14==t){const t=Kn(e);if(t===u$1)return null;let n=Gr(t);return n||(n=new ManagedObject,Vr(n,t)),n}const n=Un.get(t);return n||mt(false,`Unknown converter for type ${t}. ${eo}`),n(e)}function mn(e,t){return t||mt(false,"Expected valid element_type parameter"),hn(e,t)}function hn(e,t){if(0==Vn(e))return null;-1==or(t)&&mt(false,`Element type ${t} not supported`);const n=qn(e),r=nr(e);let s=null;if(15==t){s=new Array(r);for(let e=0;e<r;e++){const t=Rn(n,e);s[e]=un(t);}o$1.mono_wasm_deregister_root(n);}else if(14==t){s=new Array(r);for(let e=0;e<r;e++){const t=Rn(n,e);s[e]=_n(t);}o$1.mono_wasm_deregister_root(n);}else if(13==t){s=new Array(r);for(let e=0;e<r;e++){const t=Rn(n,e);s[e]=fn(t);}}else if(4==t){const e=oe$1(n,0);s=K$1().subarray(e,e+r).slice();}else if(7==t){const e=oe$1(n,2);s=Y$1().subarray(e,e+r).slice();}else {if(10!=t)throw new Error(`NotImplementedException ${t}. ${eo}`);{const e=oe$1(n,3);s=re$1().subarray(e,e+r).slice();}}return m$1(n),s}function gn(e,t){t||mt(false,"Expected valid element_type parameter");const n=qn(e),r=nr(e);let o=null;if(4==t)o=new Span(n,r,0);else if(7==t)o=new Span(n,r,1);else {if(10!=t)throw new Error(`NotImplementedException ${t}. ${eo}`);o=new Span(n,r,2);}return o}function bn(e,t){t||mt(false,"Expected valid element_type parameter");const n=qn(e),r=nr(e);let o=null;if(4==t)o=new ArraySegment(n,r,0);else if(7==t)o=new ArraySegment(n,r,1);else {if(10!=t)throw new Error(`NotImplementedException ${t}. ${eo}`);o=new ArraySegment(n,r,2);}return Vr(o,Kn(e)),o}const yn={pthreadId:0,reuseCount:0,updateCount:0,threadPrefix:"          -    ",threadName:"emscripten-loaded"},wn={};function kn(e,t,n,r){if(gr(),o$1.mono_wasm_invoke_jsexport(t,n),Bn(n))throw dn(Rn(n,0))}function Sn(e,t){if(gr(),o$1.mono_wasm_invoke_jsexport(e,t),Bn(t))throw dn(Rn(t,0))}function vn(e){const t=o$1.mono_wasm_assembly_find_method(ct$1.runtime_interop_exports_class,e,-1);if(!t)throw "Can't find method "+ct$1.runtime_interop_namespace+"."+ct$1.runtime_interop_exports_classname+"."+e;return t}const Un=new Map,Tn=new Map,En=Symbol.for("wasm bound_cs_function"),xn=Symbol.for("wasm bound_js_function"),In=Symbol.for("wasm imported_js_function"),An=32,jn=32,$n=32;function Ln(e){const t=An*e,n=Ke$1.stackAlloc(t);return g$1(n,t),n}function Rn(e,t){return e||mt(false,"Null args"),e+t*An}function Bn(e){return e||mt(false,"Null args"),0!==Vn(e)}function Nn(e,t){return e||mt(false,"Null signatures"),e+t*jn+$n}function On(e){return e||mt(false,"Null sig"),N$1(e+0)}function Cn(e){return e||mt(false,"Null sig"),N$1(e+16)}function Dn(e){return e||mt(false,"Null sig"),N$1(e+20)}function Fn(e){return e||mt(false,"Null sig"),N$1(e+24)}function Pn(e){return e||mt(false,"Null sig"),N$1(e+28)}function Mn(e){return e||mt(false,"Null signatures"),V$1(e+4)}function zn(e){return e||mt(false,"Null signatures"),V$1(e+0)}function Vn(e){return e||mt(false,"Null arg"),N$1(e+12)}function Wn(e){return e||mt(false,"Null arg"),N$1(e+13)}function Hn(e,t){e||mt(false,"Null arg"),w$1(e+12,t);}function qn(e){return e||mt(false,"Null arg"),C$1(e)}function Gn(e,t){if(e||mt(false,"Null arg"),"boolean"!=typeof t)throw new Error(`Assert failed: Value is not a Boolean: ${t} (${typeof t})`);y$1(e,t);}function Jn(e,t){e||mt(false,"Null arg"),S$1(e,t);}function Xn(e,t){e||mt(false,"Null arg"),$$1(e,t.getTime());}function Qn(e,t){e||mt(false,"Null arg"),$$1(e,t);}function Yn(e){return e||mt(false,"Null arg"),V$1(e+4)}function Zn(e,t){e||mt(false,"Null arg"),T$1(e+4,t);}function Kn(e){return e||mt(false,"Null arg"),V$1(e+4)}function er(e,t){e||mt(false,"Null arg"),T$1(e+4,t);}function tr(e){return e||mt(false,"Null arg"),function(e){let t;if(!e)throw new Error("address must be a location in the native heap");return fe$1.length>0?(t=fe$1.pop(),t._set_address(e)):t=new ge$1(e),t}(e)}function nr(e){return e||mt(false,"Null arg"),V$1(e+8)}function rr(e,t){e||mt(false,"Null arg"),T$1(e+8,t);}class ManagedObject{dispose(){Wr(this,u$1);}get isDisposed(){return this[Cr]===u$1}toString(){return `CsObject(gc_handle: ${this[Cr]})`}}class ManagedError extends Error{constructor(e){super(e),this.superStack=Object.getOwnPropertyDescriptor(this,"stack"),Object.defineProperty(this,"stack",{get:this.getManageStack});}getSuperStack(){if(this.superStack){if(void 0!==this.superStack.value)return this.superStack.value;if(void 0!==this.superStack.get)return this.superStack.get.call(this)}return super.stack}getManageStack(){if(this.managed_stack)return this.managed_stack;if(!lt$1.is_runtime_running())return this.managed_stack="... omitted managed stack trace.\n"+this.getSuperStack(),this.managed_stack;{const e=this[Cr];if(e!==u$1){const t=function(e){lt$1.assert_runtime_running();const t=Ke$1.stackSave();try{const t=Ln(3),n=Rn(t,2);return Hn(n,16),er(n,e),Sn(wn.GetManagedStackTrace,t),un(Rn(t,1))}finally{lt$1.is_runtime_running()&&Ke$1.stackRestore(t);}}(e);if(t)return this.managed_stack=t+"\n"+this.getSuperStack(),this.managed_stack}}return this.getSuperStack()}dispose(){Wr(this,u$1);}get isDisposed(){return this[Cr]===u$1}}function or(e){return 4==e?1:7==e?4:8==e||10==e?8:15==e||14==e||13==e?An:-1}class sr{constructor(e,t,n){this._pointer=e,this._length=t,this._viewType=n,this._pointer=oe$1(e,0);}_unsafe_create_view(){const e=0==this._viewType?new Uint8Array(K$1().buffer,this._pointer,this._length):1==this._viewType?new Int32Array(Y$1().buffer,this._pointer,this._length):2==this._viewType?new Float64Array(re$1().buffer,this._pointer,this._length):null;if(!e)throw new Error("NotImplementedException");return e}set(e,t){if(this.isDisposed)throw new Error("Assert failed: ObjectDisposedException");const n=this._unsafe_create_view();if(!e||!n||e.constructor!==n.constructor)throw new Error(`Assert failed: Expected ${n.constructor}`);n.set(e,t);}copyTo(e,t){if(this.isDisposed)throw new Error("Assert failed: ObjectDisposedException");const n=this._unsafe_create_view();if(!e||!n||e.constructor!==n.constructor)throw new Error(`Assert failed: Expected ${n.constructor}`);const r=n.subarray(t);e.set(r);}slice(e,t){if(this.isDisposed)throw new Error("Assert failed: ObjectDisposedException");return this._unsafe_create_view().slice(e,t)}get length(){if(this.isDisposed)throw new Error("Assert failed: ObjectDisposedException");return this._length}get byteLength(){if(this.isDisposed)throw new Error("Assert failed: ObjectDisposedException");return 0==this._viewType?this._length:1==this._viewType?this._length<<2:2==this._viewType?this._length<<3:0}}class Span extends sr{constructor(e,t,n){super(e,t,n),this.is_disposed=false;}dispose(){this.is_disposed=true;}get isDisposed(){return this.is_disposed}}class ArraySegment extends sr{constructor(e,t,n){super(e,t,n);}dispose(){Wr(this,u$1);}get isDisposed(){return this[Cr]===u$1}}const ar=[null];function ir(e){const t=e.args_count,r=e.arg_marshalers,o=e.res_converter,s=e.arg_cleanup,a=e.has_cleanup,i=e.fn,c=e.fqn;return e=null,function(l){const p=Ft();try{n$1&&e.isDisposed;const c=new Array(t);for(let e=0;e<t;e++){const t=(0,r[e])(l);c[e]=t;}const p=i(...c);if(o&&o(l,p),a)for(let e=0;e<t;e++){const t=s[e];t&&t(c[e]);}}catch(e){ko(l,e);}finally{Pt(p,"mono.callCsFunction:",c);}}}function cr(e,t){mr.set(e,t),lt$1.diagnosticTracing&&ze$1(`added module imports '${e}'`);}function lr(e,t,n){if(!e)throw new Error("Assert failed: Null reference");e[t]=n;}function pr(e,t){if(!e)throw new Error("Assert failed: Null reference");return e[t]}function ur(e,t){if(!e)throw new Error("Assert failed: Null reference");return t in e}function dr(e,t){if(!e)throw new Error("Assert failed: Null reference");return typeof e[t]}function fr(){return globalThis}const _r=new Map,mr=new Map;function hr(e,t){gr(),e&&"string"==typeof e||mt(false,"module_name must be string"),t&&"string"==typeof t||mt(false,"module_url must be string");let n=_r.get(e);const r=!n;return r&&(lt$1.diagnosticTracing&&ze$1(`importing ES6 module '${e}' from '${t}'`),n=import(((s) => typeof s === "string" && s[0] === "." && (s[1] === "/" || (s[1] === "." && s[2] === "/")) ? new URL(s, new URL("_framework/", __spawnjsBundleUrl).href).href : s)(/*! webpackIgnore: true */t)),_r.set(e,n)),Yr((async()=>{const o=await n;return r&&(mr.set(e,o),lt$1.diagnosticTracing&&ze$1(`imported ES6 module '${e}' from '${t}'`)),o}))}function gr(){lt$1.assert_runtime_running(),ct$1.mono_wasm_bindings_is_ready||mt(false,"The runtime must be initialized.");}function br(e){e();}const yr="function"==typeof globalThis.WeakRef;function wr(e){return yr?new WeakRef(e):function(e){return {deref:()=>e,dispose:()=>{e=null;}}}(e)}function kr(e,t,n,r,o,s,a){const i=`[${t}] ${n}.${r}:${o}`,c=Ft();lt$1.diagnosticTracing&&ze$1(`Binding [JSExport] ${n}.${r}:${o} from ${t} assembly`);const l=zn(a);2!==l&&mt(false,`Signature version ${l} mismatch.`);const p=Mn(a),u=new Array(p);for(let e=0;e<p;e++){const t=Nn(a,e+2),n=to(t,On(t),e+2);n||mt(false,"ERR43: argument marshaler must be resolved"),u[e]=n;}const d=Nn(a,1);let f=On(d);const _=20==f,m=26==f;_&&(f=30);const h=Vt(d,f,1),g={method:e,fullyQualifiedName:i,args_count:p,arg_marshalers:u,res_converter:h,is_async:_,is_discard_no_wait:m,isDisposed:false};let b;b=_?1==p&&h?function(e){const t=e.method,n=e.arg_marshalers[0],r=e.res_converter,o=e.fullyQualifiedName;return e=null,function(e){const s=Ft();lt$1.assert_runtime_running();const a=Ke$1.stackSave();try{const o=Ln(3);n(o,e);let s=r(o);return kn(ct$1.managedThreadTID,t,o),s=cn(o,void 0,s),s}finally{lt$1.is_runtime_running()&&Ke$1.stackRestore(a),Pt(s,"mono.callCsFunction:",o);}}}(g):2==p&&h?function(e){const t=e.method,n=e.arg_marshalers[0],r=e.arg_marshalers[1],o=e.res_converter,s=e.fullyQualifiedName;return e=null,function(e,a){const i=Ft();lt$1.assert_runtime_running();const c=Ke$1.stackSave();try{const s=Ln(4);n(s,e),r(s,a);let i=o(s);return kn(ct$1.managedThreadTID,t,s),i=cn(s,void 0,i),i}finally{lt$1.is_runtime_running()&&Ke$1.stackRestore(c),Pt(i,"mono.callCsFunction:",s);}}}(g):Sr(g):m?Sr(g):0!=p||h?1!=p||h?1==p&&h?function(e){const t=e.method,n=e.arg_marshalers[0],r=e.res_converter,o=e.fullyQualifiedName;return e=null,function(e){const s=Ft();lt$1.assert_runtime_running();const a=Ke$1.stackSave();try{const o=Ln(3);return n(o,e),Sn(t,o),r(o)}finally{lt$1.is_runtime_running()&&Ke$1.stackRestore(a),Pt(s,"mono.callCsFunction:",o);}}}(g):2==p&&h?function(e){const t=e.method,n=e.arg_marshalers[0],r=e.arg_marshalers[1],o=e.res_converter,s=e.fullyQualifiedName;return e=null,function(e,a){const i=Ft();lt$1.assert_runtime_running();const c=Ke$1.stackSave();try{const s=Ln(4);return n(s,e),r(s,a),Sn(t,s),o(s)}finally{lt$1.is_runtime_running()&&Ke$1.stackRestore(c),Pt(i,"mono.callCsFunction:",s);}}}(g):Sr(g):function(e){const t=e.method,n=e.arg_marshalers[0],r=e.fullyQualifiedName;return e=null,function(e){const o=Ft();lt$1.assert_runtime_running();const s=Ke$1.stackSave();try{const r=Ln(3);n(r,e),Sn(t,r);}finally{lt$1.is_runtime_running()&&Ke$1.stackRestore(s),Pt(o,"mono.callCsFunction:",r);}}}(g):function(e){const t=e.method,n=e.fullyQualifiedName;return e=null,function(){const e=Ft();lt$1.assert_runtime_running();const r=Ke$1.stackSave();try{const e=Ln(2);Sn(t,e);}finally{lt$1.is_runtime_running()&&Ke$1.stackRestore(r),Pt(e,"mono.callCsFunction:",n);}}}(g),b[En]=g,function(e,t,n,r,o,s){const a=`${t}.${n}`.replace(/\//g,".").split(".");let i,c=vr.get(e);c||(c={},vr.set(e,c),vr.set(e+".dll",c)),i=c;for(let e=0;e<a.length;e++){const t=a[e];if(""!=t){let e=i[t];void 0===e&&(e={},i[t]=e),e||mt(false,`${t} not found while looking up ${n}`),i=e;}}i[r]||(i[r]=s),i[`${r}.${o}`]=s;}(t,n,r,o,s,b),Pt(c,"mono.bindCsFunction:",i);}function Sr(e){const t=e.args_count,n=e.arg_marshalers,r=e.res_converter,o=e.method,s=e.fullyQualifiedName,a=e.is_async,i=e.is_discard_no_wait;return e=null,function(...e){const c=Ft();lt$1.assert_runtime_running();const l=Ke$1.stackSave();try{const s=Ln(2+t);for(let r=0;r<t;r++){const t=n[r];t&&t(s,e[r]);}let c;return a&&(c=r(s)),a?(kn(ct$1.managedThreadTID,o,s),c=cn(s,void 0,c)):i?kn(ct$1.managedThreadTID,o,s):(Sn(o,s),r&&(c=r(s))),c}finally{lt$1.is_runtime_running()&&Ke$1.stackRestore(l),Pt(c,"mono.callCsFunction:",s);}}}const vr=new Map;async function Ur(e){return gr(),vr.get(e)||await function(e){lt$1.assert_runtime_running();const t=Ke$1.stackSave();try{const t=Ln(3),n=Rn(t,1);ho(Rn(t,2),e);let r=an(n);return kn(ct$1.managedThreadTID,wn.BindAssemblyExports,t),r=cn(t,Xt,r),null==r&&(r=Promise.resolve()),r}finally{lt$1.is_runtime_running()&&Ke$1.stackRestore(t);}}(e),vr.get(e)||{}}const Tr="function"==typeof globalThis.FinalizationRegistry;let Er;const xr=[null],Ir=[null],Ar=[];let jr=1;const $r=new Map,Lr=[];let Rr=-2;function Br(e){return e<-1}function Nr(e){return e>0}function Or(e){return e<-1}Tr&&(Er=new globalThis.FinalizationRegistry(qr));const Cr=Symbol.for("wasm js_owned_gc_handle"),Dr=Symbol.for("wasm cs_owned_js_handle"),Fr=Symbol.for("wasm do_not_force_dispose");function Pr(e){return Nr(e)?xr[e]:Br(e)?Ir[0-e]:null}function Mr(e){if(gr(),e[Dr])return e[Dr];const t=Ar.length?Ar.pop():jr++;return xr[t]=e,Object.isExtensible(e)&&("function"==typeof e&&Object.prototype.hasOwnProperty.call(e,"prototype")||(e[Dr]=t)),t}function zr(e){let t;Nr(e)?(t=xr[e],xr[e]=void 0,Ar.push(e)):Br(e)&&(t=Ir[0-e],Ir[0-e]=void 0),null==t&&mt(false,"ObjectDisposedException"),void 0!==t[Dr]&&(t[Dr]=void 0);}function Vr(e,t){gr(),e[Cr]=t,Tr&&Er.register(e,t,e);const n=wr(e);$r.set(t,n);}function Wr(e,t,r){var o;gr(),e&&(t=e[Cr],e[Cr]=u$1,Tr&&Er.unregister(e)),t!==u$1&&$r.delete(t)&&!r&&lt$1.is_runtime_running()&&!Jr&&function(e){e||mt(false,"Must be valid gc_handle"),lt$1.assert_runtime_running();const t=Ke$1.stackSave();try{const t=Ln(3),r=Rn(t,2);Hn(r,14),er(r,e),n$1&&!Or(e)&&yn.isUI||Sn(wn.ReleaseJSOwnedObjectByGCHandle,t);}finally{lt$1.is_runtime_running()&&Ke$1.stackRestore(t);}}(t),Or(t)&&(o=t,Lr.push(o));}function Hr(e){const t=e[Cr];if(t==u$1)throw new Error("Assert failed: ObjectDisposedException");return t}function qr(e){lt$1.is_runtime_running()&&Wr(null,e);}function Gr(e){if(!e)return null;const t=$r.get(e);return t?t.deref():null}let Jr=false;function Xr(e,t){let n=false,r=false;Jr=true;let o=0,s=0,a=0,i=0;const c=[...$r.keys()];for(const e of c){const r=$r.get(e),o=r&&r.deref();if(Tr&&o&&Er.unregister(o),o){const s="boolean"==typeof o[Fr]&&o[Fr];if(t&&We$1(`Proxy of C# ${typeof o} with GCHandle ${e} was still alive. ${s?"keeping":"disposing"}.`),s)n=true;else {const t=lt$1.getPromiseController(o);t&&t.reject(new Error("WebWorker which is origin of the Task is being terminated.")),"function"==typeof o.dispose&&o.dispose(),o[Cr]===e&&(o[Cr]=u$1),!yr&&r&&r.dispose(),a++;}}}n||($r.clear(),Tr&&(Er=new globalThis.FinalizationRegistry(qr)));const l=(e,n)=>{const o=n[e],s=o&&"boolean"==typeof o[Fr]&&o[Fr];if(s||(n[e]=void 0),o)if(t&&We$1(`Proxy of JS ${typeof o} with JSHandle ${e} was still alive. ${s?"keeping":"disposing"}.`),s)r=true;else {const t=lt$1.getPromiseController(o);t&&t.reject(new Error("WebWorker which is origin of the Task is being terminated.")),"function"==typeof o.dispose&&o.dispose(),o[Dr]===e&&(o[Dr]=void 0),i++;}};for(let e=0;e<xr.length;e++)l(e,xr);for(let e=0;e<Ir.length;e++)l(e,Ir);if(r||(xr.length=1,Ir.length=1,jr=1,Ar.length=0),Lr.length=0,Rr=-2,e){for(const e of ar)if(e){const t=e[In];t&&(t.disposed=true,o++);}ar.length=1;const e=[...vr.values()];for(const t of e)for(const e in t){const n=t[e][En];n&&(n.disposed=true,s++);}vr.clear();}Ve$1(`forceDisposeProxies done: ${o} imports, ${s} exports, ${a} GCHandles, ${i} JSHandles.`);}function Qr(e){return Promise.resolve(e)===e||("object"==typeof e||"function"==typeof e)&&"function"==typeof e.then}function Yr(e){const{promise:t,promise_control:n}=_t();return e().then((e=>n.resolve(e))).catch((e=>n.reject(e))),t}const Zr=Symbol.for("wasm promise_holder");class Kr extends ManagedObject{constructor(e,t,n,r){super(),this.promise=e,this.gc_handle=t,this.promiseHolderPtr=n,this.res_converter=r,this.isResolved=false,this.isPosted=false,this.isPostponed=false,this.data=null,this.reason=void 0;}setIsResolving(){return  true}resolve(e){lt$1.is_runtime_running()?(this.isResolved&&mt(false,"resolve could be called only once"),this.isDisposed&&mt(false,"resolve is already disposed."),this.isResolved=true,this.complete_task_wrapper(e,null)):lt$1.diagnosticTracing&&ze$1("This promise resolution can't be propagated to managed code, mono runtime already exited.");}reject(e){lt$1.is_runtime_running()?(e||(e=new Error),this.isResolved&&mt(false,"reject could be called only once"),this.isDisposed&&mt(false,"resolve is already disposed."),e[Zr],this.isResolved=true,this.complete_task_wrapper(null,e)):lt$1.diagnosticTracing&&ze$1("This promise rejection can't be propagated to managed code, mono runtime already exited.");}cancel(){if(lt$1.is_runtime_running())if(this.isResolved&&mt(false,"cancel could be called only once"),this.isDisposed&&mt(false,"resolve is already disposed."),this.isPostponed)this.isResolved=true,void 0!==this.reason?this.complete_task_wrapper(null,this.reason):this.complete_task_wrapper(this.data,null);else {const e=this.promise;lt$1.assertIsControllablePromise(e);const t=lt$1.getPromiseController(e),n=new Error("OperationCanceledException");n[Zr]=this,t.reject(n);}else lt$1.diagnosticTracing&&ze$1("This promise cancelation can't be propagated to managed code, mono runtime already exited.");}complete_task_wrapper(e,t){try{this.isPosted&&mt(!1,"Promise is already posted to managed."),this.isPosted=!0,Wr(this,this.gc_handle,!0),function(e,t,n,r){lt$1.assert_runtime_running();const o=Ke$1.stackSave();try{const o=Ln(5),s=Rn(o,2);Hn(s,14),er(s,e);const a=Rn(o,3);if(t)ko(a,t);else {Hn(a,0);const e=Rn(o,4);r||mt(!1,"res_converter missing"),r(e,n);}kn(ct$1.ioThreadTID,wn.CompleteTask,o);}finally{lt$1.is_runtime_running()&&Ke$1.stackRestore(o);}}(this.gc_handle,t,e,this.res_converter||vo);}catch(e){try{lt$1.mono_exit(1,e);}catch(e){}}}}const eo="For more information see https://aka.ms/dotnet-wasm-jsinterop";function to(e,t,n){if(0===t||1===t||2===t||26===t)return;let r,o,s,a;o=Wt(Dn(e)),s=Wt(Fn(e)),a=Wt(Pn(e));const i=Cn(e);r=no(i),19===t&&(t=i);const c=no(t),l=Dn(e),p=n*An;return (e,t)=>{c(e+p,t,l,r,o,s,a);}}function no(e){if(0===e||1===e)return;const t=Tn.get(e);return t&&"function"==typeof t||mt(false,`ERR30: Unknown converter for type ${e}`),t}function ro(e,t){null==t?Hn(e,0):(Hn(e,3),Gn(e,t));}function oo(e,t){null==t?Hn(e,0):(Hn(e,4),function(e,t){e||mt(false,"Null arg"),w$1(e,t);}(e,t));}function so(e,t){null==t?Hn(e,0):(Hn(e,5),function(e,t){e||mt(false,"Null arg"),k$1(e,t);}(e,t));}function ao(e,t){null==t?Hn(e,0):(Hn(e,6),function(e,t){e||mt(false,"Null arg"),U$1(e,t);}(e,t));}function io(e,t){null==t?Hn(e,0):(Hn(e,7),function(e,t){e||mt(false,"Null arg"),T$1(e,t);}(e,t));}function co(e,t){null==t?Hn(e,0):(Hn(e,8),function(e,t){if(e||mt(false,"Null arg"),!Number.isSafeInteger(t))throw new Error(`Assert failed: Value is not an integer: ${t} (${typeof t})`);$$1(e,t);}(e,t));}function lo(e,t){null==t?Hn(e,0):(Hn(e,9),function(e,t){e||mt(false,"Null arg"),A$1(e,t);}(e,t));}function po(e,t){null==t?Hn(e,0):(Hn(e,10),Qn(e,t));}function uo(e,t){null==t?Hn(e,0):(Hn(e,11),function(e,t){e||mt(false,"Null arg"),j$1(e,t);}(e,t));}function fo(e,t){null==t?Hn(e,0):(Hn(e,12),Jn(e,t));}function _o(e,t){if(null==t)Hn(e,0);else {if(!(t instanceof Date))throw new Error("Assert failed: Value is not a Date");Hn(e,17),Xn(e,t);}}function mo(e,t){if(null==t)Hn(e,0);else {if(!(t instanceof Date))throw new Error("Assert failed: Value is not a Date");Hn(e,18),Xn(e,t);}}function ho(e,t){if(null==t)Hn(e,0);else {if(Hn(e,15),"string"!=typeof t)throw new Error("Assert failed: Value is not a String");go(e,t);}}function go(e,t){{const n=tr(e);try{!function(e,t){if(t.clear(),null!==e)if("symbol"==typeof e)Ce$1(e,t);else {if("string"!=typeof e)throw new Error("Expected string argument, got "+typeof e);if(0===e.length)Ce$1(e,t);else {if(e.length<=256){const n=be$1.get(e);if(n)return void t.set(n)}De$1(e,t);}}}(t,n);}finally{n.release();}}}function bo(e){Hn(e,0);}function yo(e,t,r,o,s,a,i){if(null==t)return void Hn(e,0);if(!(t&&t instanceof Function))throw new Error("Assert failed: Value is not a Function");const c=function(e){const r=Rn(e,0),l=Rn(e,1),p=Rn(e,2),u=Rn(e,3),d=Rn(e,4),f=ct$1.isPendingSynchronousCall;try{let e,r,f;n$1&&c.isDisposed,s&&(e=s(p)),a&&(r=a(u)),i&&(f=i(d)),ct$1.isPendingSynchronousCall=!0;const _=t(e,r,f);o&&o(l,_);}catch(e){ko(r,e);}finally{ct$1.isPendingSynchronousCall=f;}};c[xn]=true,c.isDisposed=false,c.dispose=()=>{c.isDisposed=true;},Zn(e,Mr(c)),Hn(e,25);}function wo(e,t,n,r){const o=30==Vn(e);if(null==t)return void Hn(e,0);if(!Qr(t))throw new Error("Assert failed: Value is not a Promise");const s=o?Kn(e):Lr.length?Lr.pop():Rr--;o||(er(e,s),Hn(e,20));const a=new Kr(t,s,0,r);Vr(a,s),t.then((e=>a.resolve(e)),(e=>a.reject(e)));}function ko(e,t){if(null==t)Hn(e,0);else if(t instanceof ManagedError)Hn(e,16),er(e,Hr(t));else {if("object"!=typeof t&&"string"!=typeof t)throw new Error("Assert failed: Value is not an Error "+typeof t);Hn(e,27),go(e,t.toString());const n=t[Dr];Zn(e,n||Mr(t));}}function So(e,t){if(null==t)Hn(e,0);else {if(void 0!==t[Cr])throw new Error(`Assert failed: JSObject proxy of ManagedObject proxy is not supported. ${eo}`);if("function"!=typeof t&&"object"!=typeof t)throw new Error(`Assert failed: JSObject proxy of ${typeof t} is not supported`);Hn(e,13),Zn(e,Mr(t));}}function vo(e,t){if(null==t)Hn(e,0);else {const n=t[Cr],r=typeof t;if(void 0===n)if("string"===r||"symbol"===r)Hn(e,15),go(e,t);else if("number"===r)Hn(e,10),Qn(e,t);else {if("bigint"===r)throw new Error("NotImplementedException: bigint");if("boolean"===r)Hn(e,3),Gn(e,t);else if(t instanceof Date)Hn(e,17),Xn(e,t);else if(t instanceof Error)ko(e,t);else if(t instanceof Uint8Array)To(e,t,4);else if(t instanceof Float64Array)To(e,t,10);else if(t instanceof Int32Array)To(e,t,7);else if(Array.isArray(t))To(e,t,14);else {if(t instanceof Int16Array||t instanceof Int8Array||t instanceof Uint8ClampedArray||t instanceof Uint16Array||t instanceof Uint32Array||t instanceof Float32Array)throw new Error("NotImplementedException: TypedArray");if(Qr(t))wo(e,t);else {if(t instanceof Span)throw new Error("NotImplementedException: Span");if("object"!=r)throw new Error(`JSObject proxy is not supported for ${r} ${t}`);{const n=Mr(t);Hn(e,13),Zn(e,n);}}}}else {if(Hr(t),t instanceof ArraySegment)throw new Error("NotImplementedException: ArraySegment. "+eo);if(t instanceof ManagedError)Hn(e,16),er(e,n);else {if(!(t instanceof ManagedObject))throw new Error("NotImplementedException "+r+". "+eo);Hn(e,14),er(e,n);}}}}function Uo(e,t,n){n||mt(false,"Expected valid element_type parameter"),To(e,t,n);}function To(e,t,n){if(null==t)Hn(e,0);else {const r=or(n);-1==r&&mt(false,`Element type ${n} not supported`);const s=t.length,a=r*s,i=_$1(a);if(15==n){if(!Array.isArray(t))throw new Error("Assert failed: Value is not an Array");g$1(i,a),o$1.mono_wasm_register_root(i,a,"marshal_array_to_cs");for(let e=0;e<s;e++)ho(Rn(i,e),t[e]);}else if(14==n){if(!Array.isArray(t))throw new Error("Assert failed: Value is not an Array");g$1(i,a),o$1.mono_wasm_register_root(i,a,"marshal_array_to_cs");for(let e=0;e<s;e++)vo(Rn(i,e),t[e]);}else if(13==n){if(!Array.isArray(t))throw new Error("Assert failed: Value is not an Array");g$1(i,a);for(let e=0;e<s;e++)So(Rn(i,e),t[e]);}else if(4==n){if(!(Array.isArray(t)||t instanceof Uint8Array))throw new Error("Assert failed: Value is not an Array or Uint8Array");K$1().subarray(i,i+s).set(t);}else if(7==n){if(!(Array.isArray(t)||t instanceof Int32Array))throw new Error("Assert failed: Value is not an Array or Int32Array");const e=oe$1(i,2);Y$1().subarray(e,e+s).set(t);}else {if(10!=n)throw new Error("not implemented");{if(!(Array.isArray(t)||t instanceof Float64Array))throw new Error("Assert failed: Value is not an Array or Float64Array");const e=oe$1(i,3);re$1().subarray(e,e+s).set(t);}}Jn(e,i),Hn(e,21),function(e,t){e||mt(false,"Null arg"),w$1(e+13,t);}(e,n),rr(e,t.length);}}function Eo(e,t,n){if(n||mt(false,"Expected valid element_type parameter"),t.isDisposed)throw new Error("Assert failed: ObjectDisposedException");Io(n,t._viewType),Hn(e,23),Jn(e,t._pointer),rr(e,t.length);}function xo(e,t,n){n||mt(false,"Expected valid element_type parameter");const r=Hr(t);r||mt(false,"Only roundtrip of ArraySegment instance created by C#"),Io(n,t._viewType),Hn(e,22),Jn(e,t._pointer),rr(e,t.length),er(e,r);}function Io(e,t){if(4==e){if(0!=t)throw new Error("Assert failed: Expected MemoryViewType.Byte")}else if(7==e){if(1!=t)throw new Error("Assert failed: Expected MemoryViewType.Int32")}else {if(10!=e)throw new Error(`NotImplementedException ${e} `);if(2!=t)throw new Error("Assert failed: Expected MemoryViewType.Double")}}const Ao={now:function(){return Date.now()}};function jo(e){ void 0===globalThis.performance&&(globalThis.performance=Ao),e.require=et$1.require,e.scriptDirectory=lt$1.scriptDirectory,Ke$1.locateFile===Ke$1.__locateFile&&(Ke$1.locateFile=lt$1.locateFile),e.fetch=lt$1.fetch_like,e.ENVIRONMENT_IS_WORKER=ot$1;}function $o(){if("function"!=typeof globalThis.fetch||"function"!=typeof globalThis.AbortController)throw new Error(tt$1?"Please install `node-fetch` and `node-abort-controller` npm packages to enable HTTP client support. See also https://aka.ms/dotnet-wasm-features":"This browser doesn't support fetch API. Please use a modern browser. See also https://aka.ms/dotnet-wasm-features")}function Lo(){if("undefined"!=typeof Request&&"body"in Request.prototype&&"function"==typeof ReadableStream&&"function"==typeof TransformStream){let e=false;const t=new Request("",{body:new ReadableStream,method:"POST",get duplex(){return e=true,"half"}}).headers.has("Content-Type");return e&&!t}return  false}function Ro(){return "undefined"!=typeof Response&&"body"in Response.prototype&&"function"==typeof ReadableStream}function Bo(){return $o(),gr(),{abortController:new AbortController}}function No(e){e.catch((e=>{e&&"AbortError"!==e&&"AbortError"!==e.name&&ze$1("http muted: "+e);}));}function Oo(e){try{e.isAborted||(e.streamWriter&&(No(e.streamWriter.abort()),e.isAborted=!0),e.streamReader&&(No(e.streamReader.cancel()),e.isAborted=!0)),e.isAborted||e.abortController.signal.aborted||e.abortController.abort("AbortError");}catch(e){}}function Co(e,t,n){n>0||mt(false,"expected bufferLength > 0");const r=new Span(t,n,0).slice();return Yr((async()=>{e.streamWriter||mt(false,"expected streamWriter"),e.responsePromise||mt(false,"expected fetch promise");try{await e.streamWriter.ready,await e.streamWriter.write(r);}catch(e){throw new Error("BrowserHttpWriteStream.Rejected")}}))}function Do(e){return e||mt(false,"expected controller"),Yr((async()=>{e.streamWriter||mt(false,"expected streamWriter"),e.responsePromise||mt(false,"expected fetch promise");try{await e.streamWriter.ready,await e.streamWriter.close();}catch(e){throw new Error("BrowserHttpWriteStream.Rejected")}}))}function Fo(e,t,n,r,o,s){const a=new TransformStream;return e.streamWriter=a.writable.getWriter(),No(e.streamWriter.closed),No(e.streamWriter.ready),Mo(e,t,n,r,o,s,a.readable)}function Po(e,t,n,r,o,s,a,i){return Mo(e,t,n,r,o,s,new Span(a,i,0).slice())}function Mo(e,t,n,r,o,s,a){$o(),gr(),t&&"string"==typeof t||mt(false,"expected url string"),n&&r&&Array.isArray(n)&&Array.isArray(r)&&n.length===r.length||mt(false,"expected headerNames and headerValues arrays"),o&&s&&Array.isArray(o)&&Array.isArray(s)&&o.length===s.length||mt(false,"expected headerNames and headerValues arrays");const i=new Headers;for(let e=0;e<n.length;e++)i.append(n[e],r[e]);const c={body:a,headers:i,signal:e.abortController.signal};"undefined"!=typeof ReadableStream&&a instanceof ReadableStream&&(c.duplex="half");for(let e=0;e<o.length;e++)c[o[e]]=s[e];return e.responsePromise=Yr((()=>lt$1.fetch_like(t,c).then((t=>(e.response=t,null))))),e.responsePromise.then((()=>{if(e.response||mt(false,"expected response"),e.responseHeaderNames=[],e.responseHeaderValues=[],e.response.headers&&e.response.headers.entries){const t=e.response.headers.entries();for(const n of t)e.responseHeaderNames.push(n[0]),e.responseHeaderValues.push(n[1]);}})).catch((()=>{})),e.responsePromise}function zo(e){var t;return null===(t=e.response)||void 0===t?void 0:t.type}function Vo(e){var t,n;return null!==(n=null===(t=e.response)||void 0===t?void 0:t.status)&&void 0!==n?n:0}function Wo(e){return e.responseHeaderNames||mt(false,"expected responseHeaderNames"),e.responseHeaderNames}function Ho(e){return e.responseHeaderValues||mt(false,"expected responseHeaderValues"),e.responseHeaderValues}function qo(e){return Yr((async()=>{const t=await e.response.arrayBuffer();return e.responseBuffer=t,e.currentBufferOffset=0,t.byteLength}))}function Go(e,t){if(e||mt(false,"expected controller"),e.responseBuffer||mt(false,"expected resoved arrayBuffer"),null==e.currentBufferOffset&&mt(false,"expected currentBufferOffset"),e.currentBufferOffset==e.responseBuffer.byteLength)return 0;const n=new Uint8Array(e.responseBuffer,e.currentBufferOffset);t.set(n,0);const r=Math.min(t.byteLength,n.byteLength);return e.currentBufferOffset+=r,r}function Jo(e,t,n){const r=new Span(t,n,0);return Yr((async()=>{if(await e.responsePromise,e.response||mt(false,"expected response"),!e.response.body)return 0;if(e.streamReader||(e.streamReader=e.response.body.getReader(),No(e.streamReader.closed)),e.currentStreamReaderChunk&&void 0!==e.currentBufferOffset||(e.currentStreamReaderChunk=await e.streamReader.read(),e.currentBufferOffset=0),e.currentStreamReaderChunk.done){if(e.isAborted)throw new Error("OperationCanceledException");return 0}const t=e.currentStreamReaderChunk.value.byteLength-e.currentBufferOffset;t>0||mt(false,"expected remaining_source to be greater than 0");const n=Math.min(t,r.byteLength),o=e.currentStreamReaderChunk.value.subarray(e.currentBufferOffset,e.currentBufferOffset+n);return r.set(o,0),e.currentBufferOffset+=n,t==n&&(e.currentStreamReaderChunk=void 0),n}))}let Xo,Qo,Yo=0;function Zo(){if(!lt$1.isChromium)return;const e=(new Date).valueOf(),t=e+36e4;for(let n=Math.max(e+1e3,Yo);n<t;n+=1e3){const t=n-e;globalThis.setTimeout(Ko,t);}Yo=t;}function Ko(){if(Ke$1.maybeExit(),lt$1.is_runtime_running()){try{o$1.mono_wasm_execute_timer();}catch(e){lt$1.mono_exit(1,e);}es();}}function es(){if(Xo=void 0,Ke$1.maybeExit(),lt$1.is_runtime_running())try{o$1.mono_background_exec();}catch(e){lt$1.mono_exit(1,e);}}function mono_wasm_schedule_timer_tick(){if(Ke$1.maybeExit(),lt$1.is_runtime_running()){Qo=void 0;try{o$1.mono_wasm_execute_timer();}catch(e){lt$1.mono_exit(1,e);}}}class ts{constructor(){this.queue=[],this.offset=0;}getLength(){return this.queue.length-this.offset}isEmpty(){return 0==this.queue.length}enqueue(e){this.queue.push(e);}dequeue(){if(0===this.queue.length)return;const e=this.queue[this.offset];return this.queue[this.offset]=null,2*++this.offset>=this.queue.length&&(this.queue=this.queue.slice(this.offset),this.offset=0),e}peek(){return this.queue.length>0?this.queue[this.offset]:void 0}drain(e){for(;this.getLength();)e(this.dequeue());}}const ns=Symbol.for("wasm ws_pending_send_buffer"),rs=Symbol.for("wasm ws_pending_send_buffer_offset"),os=Symbol.for("wasm ws_pending_send_buffer_type"),ss=Symbol.for("wasm ws_pending_receive_event_queue"),as=Symbol.for("wasm ws_pending_receive_promise_queue"),is=Symbol.for("wasm ws_pending_open_promise"),cs=Symbol.for("wasm wasm_ws_pending_open_promise_used"),ls=Symbol.for("wasm wasm_ws_pending_error"),ps=Symbol.for("wasm ws_pending_close_promises"),us=Symbol.for("wasm ws_pending_send_promises"),ds=Symbol.for("wasm ws_is_aborted"),fs=Symbol.for("wasm wasm_ws_close_sent"),_s=Symbol.for("wasm wasm_ws_close_received"),ms=Symbol.for("wasm ws_receive_status_ptr"),hs=65536,gs=new Uint8Array;function bs(e){var t,n;return e.readyState!=WebSocket.CLOSED?null!==(t=e.readyState)&&void 0!==t?t:-1:0==e[ss].getLength()?null!==(n=e.readyState)&&void 0!==n?n:-1:e[fs]?WebSocket.CLOSING:WebSocket.OPEN}function ys(e,t,n){let r;!function(){if(at$1)throw new Error("WebSockets are not supported in shell JS engine.");if("function"!=typeof globalThis.WebSocket)throw new Error(tt$1?"Please install `ws` npm package to enable networking support. See also https://aka.ms/dotnet-wasm-features":"This browser doesn't support WebSocket API. Please use a modern browser. See also https://aka.ms/dotnet-wasm-features")}(),gr(),e&&"string"==typeof e||mt(false,"ERR12: Invalid uri "+typeof e);try{r=new globalThis.WebSocket(e,t||void 0);}catch(e){throw We$1("WebSocket error in ws_wasm_create: "+e.toString()),e}const{promise_control:o}=_t();r[ss]=new ts,r[as]=new ts,r[is]=o,r[us]=[],r[ps]=[],r[ms]=oe$1(n,0),r.binaryType="arraybuffer";const s=()=>{try{if(r[ds])return;if(!lt$1.is_runtime_running())return;o.resolve(r),Zo();}catch(e){We$1("failed to propagate WebSocket open event: "+e.toString());}},a=e=>{try{if(r[ds])return;if(!lt$1.is_runtime_running())return;!function(e,t){const n=e[ss],r=e[as];if("string"==typeof t.data)n.enqueue({type:0,data:je$1(t.data),offset:0});else {if("ArrayBuffer"!==t.data.constructor.name)throw new Error("ERR19: WebSocket receive expected ArrayBuffer");n.enqueue({type:1,data:new Uint8Array(t.data),offset:0});}if(r.getLength()&&n.getLength()>1)throw new Error("ERR21: Invalid WS state");for(;r.getLength()&&n.getLength();){const t=r.dequeue();Es(e,n,t.buffer_ptr,t.buffer_length),t.resolve();}Zo();}(r,e),Zo();}catch(e){We$1("failed to propagate WebSocket message event: "+e.toString());}},i=e=>{try{if(r.removeEventListener("message",a),r[ds])return;if(!lt$1.is_runtime_running())return;r[_s]=!0,r.close_status=e.code,r.close_status_description=e.reason,r[cs]&&o.reject(new Error(e.reason));for(const e of r[ps])e.resolve();Ke$1.safeSetTimeout((()=>{r[as].drain((e=>{T$1(n,0),T$1(n+4,2),T$1(n+8,1),e.resolve();}));}),0);}catch(e){We$1("failed to propagate WebSocket close event: "+e.toString());}},c=e=>{try{if(r[ds])return;if(!lt$1.is_runtime_running())return;r.removeEventListener("message",a);const t=e.message?"WebSocket error: "+e.message:"WebSocket error";We$1(t),r[ls]=t,Ts(r,new Error(t));}catch(e){We$1("failed to propagate WebSocket error event: "+e.toString());}};return r.addEventListener("message",a),r.addEventListener("open",s,{once:true}),r.addEventListener("close",i,{once:true}),r.addEventListener("error",c,{once:true}),r.dispose=()=>{r.removeEventListener("message",a),r.removeEventListener("open",s),r.removeEventListener("close",i),r.removeEventListener("error",c),Us(r);},r}function ws(e){if(e||mt(false,"ERR17: expected ws instance"),e[ls])return xs(e[ls]);const t=e[is];return e[cs]=true,t.promise}function ks(e,t,n,r,o){if(e||mt(false,"ERR17: expected ws instance"),e[ls])return xs(e[ls]);if(e[ds]||e[fs])return xs("InvalidState: The WebSocket is not connected.");if(e.readyState==WebSocket.CLOSED)return null;const s=function(e,t,n,r){let o=e[ns],s=0;const a=t.byteLength;if(o){if(s=e[rs],n=e[os],0!==a){if(s+a>o.length){const n=new Uint8Array(1.5*(s+a+50));n.set(o,0),n.subarray(s).set(t),e[ns]=o=n;}else o.subarray(s).set(t);s+=a,e[rs]=s;}}else r?0!==a&&(o=t,s=a):(0!==a&&(o=t.slice(),s=a,e[rs]=s,e[ns]=o),e[os]=n);return r?0==s||null==o?gs:0===n?function(e){return void 0===ve$1?Ke$1.UTF8ArrayToString(e,0,e.byteLength):ve$1.decode(e)}(Fe$1(o,0,s)):o.subarray(0,s):null}(e,new Uint8Array(K$1().buffer,oe$1(t,0),n),r,o);return o&&s?function(e,t){if(e.send(t),e[ns]=null,e.bufferedAmount<hs)return null;const{promise:n,promise_control:r}=_t(),o=e[us];o.push(r);let s=1;const a=()=>{try{if(0===e.bufferedAmount)r.resolve();else {const t=e.readyState;if(t!=WebSocket.OPEN&&t!=WebSocket.CLOSING)r.reject(new Error(`InvalidState: ${t} The WebSocket is not connected.`));else if(!r.isDone)return globalThis.setTimeout(a,s),void(s=Math.min(1.5*s,1e3))}const t=o.indexOf(r);t>-1&&o.splice(t,1);}catch(e){We$1("WebSocket error in web_socket_send_and_wait: "+e.toString()),r.reject(e);}};return globalThis.setTimeout(a,0),n}(e,s):null}function Ss(e,t,n){if(e||mt(false,"ERR18: expected ws instance"),e[ls])return xs(e[ls]);if(e[ds]){const t=e[ms];return T$1(t,0),T$1(t+4,2),T$1(t+8,1),null}const r=e[ss],o=e[as];if(r.getLength())return 0!=o.getLength()&&mt(false,"ERR20: Invalid WS state"),Es(e,r,t,n),null;if(e[_s]){const t=e[ms];return T$1(t,0),T$1(t+4,2),T$1(t+8,1),null}const{promise:s,promise_control:a}=_t(),i=a;return i.buffer_ptr=oe$1(t,0),i.buffer_length=n,o.enqueue(i),s}function vs(e,t,n,r){if(e||mt(false,"ERR19: expected ws instance"),e[ds]||e[fs]||e.readyState==WebSocket.CLOSED)return null;if(e[ls])return xs(e[ls]);if(e[fs]=true,r){const{promise:r,promise_control:o}=_t();return e[ps].push(o),"string"==typeof n?e.close(t,n):e.close(t),r}return "string"==typeof n?e.close(t,n):e.close(t),null}function Us(e){if(e||mt(false,"ERR18: expected ws instance"),!e[ds]&&!e[fs]){e[ds]=true,Ts(e,new Error("OperationCanceledException"));try{e.close(1e3,"Connection was aborted.");}catch(e){We$1("WebSocket error in ws_wasm_abort: "+e.toString());}}}function Ts(e,t){const n=e[is],r=e[cs];n&&r&&n.reject(t);for(const n of e[ps])n.reject(t);for(const n of e[us])n.reject(t);e[as].drain((e=>{e.reject(t);}));}function Es(e,t,n,r){const o=t.peek(),s=Math.min(r,o.data.length-o.offset);if(s>0){const e=o.data.subarray(o.offset,o.offset+s);new Uint8Array(K$1().buffer,oe$1(n,0),r).set(e,0),o.offset+=s;}const a=o.data.length===o.offset?1:0;a&&t.dequeue();const i=e[ms];T$1(i,s),T$1(i+4,o.type),T$1(i+8,a);}function xs(e){return function(e){const{promise:t,promise_control:n}=_t();return e.then((e=>n.resolve(e))).catch((e=>n.reject(e))),t}(Promise.reject(new Error(e)))}function Is(e,t,n){lt$1.diagnosticTracing&&ze$1(`Loaded:${e.name} as ${e.behavior} size ${n.length} from ${t}`);const r=Ft(),s="string"==typeof e.virtualPath?e.virtualPath:e.name;let a=null;switch(e.behavior){case "dotnetwasm":case "js-module-threads":case "js-module-diagnostics":case "symbols":break;case "resource":case "assembly":case "pdb":lt$1._loaded_files.push({url:t,file:s});case "heap":case "icu":a=function(e){const t=e.length+16;let n=Ke$1._sbrk(t);if(n<=0){if(n=Ke$1._sbrk(t),n<=0)throw He$1(`sbrk failed to allocate ${t} bytes, and failed upon retry.`),new Error("Out of memory");We$1(`sbrk failed to allocate ${t} bytes, but succeeded upon retry!`);}return new Uint8Array(K$1().buffer,n,e.length).set(e),n}(n);break;case "vfs":{const e=s.lastIndexOf("/");let t=e>0?s.substring(0,e):null,r=e>0?s.substring(e+1):s;r.startsWith("/")&&(r=r.substring(1)),t?(t.startsWith("/")||(t="/"+t),ze$1(`Creating directory '${t}'`),Ke$1.FS_createPath("/",t,true,true)):t="/",lt$1.diagnosticTracing&&ze$1(`Creating file '${r}' in directory '${t}'`),Ke$1.FS_createDataFile(t,r,n,true,true,true);break}default:throw new Error(`Unrecognized asset behavior:${e.behavior}, for asset ${e.name}`)}if("assembly"===e.behavior){if(!o$1.mono_wasm_add_assembly(s,a,n.length)){const e=lt$1._loaded_files.findIndex((e=>e.file==s));lt$1._loaded_files.splice(e,1);}}else "pdb"===e.behavior?o$1.mono_wasm_add_assembly(s,a,n.length):"icu"===e.behavior?function(e){if(!o$1.mono_wasm_load_icu_data(e))throw new Error("Failed to load ICU data")}(a):"resource"===e.behavior&&o$1.mono_wasm_add_satellite_assembly(s,e.culture||"",a,n.length);Pt(r,"mono.instantiateAsset:",e.name),++lt$1.actual_instantiated_assets_count;}async function As(e){try{const n=await e.pendingDownloadInternal.response;t=await n.text(),Ge$1&&mt(!1,"Another symbol map was already loaded"),Ge$1=t,lt$1.diagnosticTracing&&ze$1(`Deferred loading of ${t.length}ch symbol map`);}catch(t){Ve$1(`Error loading symbol file ${e.name}: ${JSON.stringify(t)}`);}var t;}function js(){return lt$1.loadedFiles}const $s={};function Ls(e){let t=$s[e];if("string"!=typeof t){const n=o$1.mono_jiterp_get_opcode_info(e,0);$s[e]=t=Le$1(n);}return t}const Rs=2,Bs=64,Ns=64,Os=-2147483648,Cs={};class Ds{constructor(){this.locals=new Map,this.permanentFunctionTypeCount=0,this.permanentFunctionTypes={},this.permanentFunctionTypesByShape={},this.permanentFunctionTypesByIndex={},this.functionTypesByIndex={},this.permanentImportedFunctionCount=0,this.permanentImportedFunctions={},this.nextImportIndex=0,this.functions=[],this.estimatedExportBytes=0,this.frame=0,this.traceBuf=[],this.branchTargets=new Set,this.backBranchOffsets=[],this.callHandlerReturnAddresses=[],this.backBranchTraceLevel=0,this.compressImportNames=false,this.lockImports=false,this._assignParameterIndices=e=>{let t=0;for(const n in e)this.locals.set(n,t),t++;return t},this.stack=[new Fs],this.clear(),this.cfg=new Ps(this),this.defineType("__cpp_exception",{ptr:127},64,true);}clear(){if(this.options=_a(),this.options.maxModuleSize>=24576)throw new Error(`blobBuilderCapacity 24576 is not large enough for jiterpreter-max-module-size of ${this.options.maxModuleSize}`);this.stackSize=1,this.inSection=false,this.inFunction=false,this.lockImports=false,this.locals.clear(),this.functionTypeCount=this.permanentFunctionTypeCount,this.functionTypes=Object.create(this.permanentFunctionTypes),this.functionTypesByShape=Object.create(this.permanentFunctionTypesByShape),this.functionTypesByIndex=Object.create(this.permanentFunctionTypesByIndex),this.nextImportIndex=0,this.importedFunctionCount=0,this.importedFunctions=Object.create(this.permanentImportedFunctions);for(const e in this.importedFunctions)this.importedFunctions[e].index=void 0;this.functions.length=0,this.estimatedExportBytes=0,this.argumentCount=0,this.current.clear(),this.traceBuf.length=0,this.branchTargets.clear(),this.activeBlocks=0,this.backBranchOffsets.length=0,this.callHandlerReturnAddresses.length=0,this.allowNullCheckOptimization=this.options.eliminateNullChecks,this.containsSimd=false,this.containsAtomics=false;}_push(){this.stackSize++,this.stackSize>=this.stack.length&&this.stack.push(new Fs),this.current.clear();}_pop(e){if(this.stackSize<=1)throw new Error("Stack empty");const t=this.current;return this.stackSize--,e?(this.appendULeb(t.size),t.copyTo(this.current),null):t.getArrayView(false).slice(0,t.size)}setImportFunction(e,t){const n=this.importedFunctions[e];if(!n)throw new Error("No import named "+e);n.func=t;}getExceptionTag(){const e=Ke$1.wasmExports.__cpp_exception;return void 0!==e&&(e instanceof WebAssembly.Tag||mt(false,`expected __cpp_exception export from dotnet.wasm to be WebAssembly.Tag but was ${e}`)),e}getWasmImports(){const e=ct$1.getMemory();e instanceof WebAssembly.Memory||mt(false,`expected heap import to be WebAssembly.Memory but was ${e}`);const t=this.getExceptionTag(),n={m:{h:e}};t&&(n.x={e:t});const r=this.getImportsToEmit();for(let e=0;e<r.length;e++){const t=r[e];if("function"!=typeof t.func)throw new Error(`Import '${t.name}' not found or not a function`);const o=this.getCompressedName(t);let s=n[t.module];s||(s=n[t.module]={}),s[o]=t.func;}return n}get bytesGeneratedSoFar(){const e=this.compressImportNames?8:20;return this.stack[0].size+32+this.importedFunctionCount*e+2*this.functions.length+this.estimatedExportBytes}get current(){return this.stack[this.stackSize-1]}get size(){return this.current.size}appendU8(e){if(e!=e>>>0||e>255)throw new Error(`Byte out of range: ${e}`);return this.current.appendU8(e)}appendSimd(e,t){return this.current.appendU8(253),0|e||0===e&&true===t||mt(false,"Expected non-v128_load simd opcode or allowLoad==true"),this.current.appendULeb(e)}appendAtomic(e,t){return this.current.appendU8(254),0|e||0===e&&true===t||mt(false,"Expected non-notify atomic opcode or allowNotify==true"),this.current.appendU8(e)}appendU32(e){return this.current.appendU32(e)}appendF32(e){return this.current.appendF32(e)}appendF64(e){return this.current.appendF64(e)}appendBoundaryValue(e,t){return this.current.appendBoundaryValue(e,t)}appendULeb(e){return this.current.appendULeb(e)}appendLeb(e){return this.current.appendLeb(e)}appendLebRef(e,t){return this.current.appendLebRef(e,t)}appendBytes(e){return this.current.appendBytes(e)}appendName(e){return this.current.appendName(e)}ret(e){this.ip_const(e),this.appendU8(15);}i32_const(e){this.appendU8(65),this.appendLeb(e);}ptr_const(e){this.appendU8(65),this.appendLeb(0|e);}ip_const(e){this.appendU8(65),this.appendLeb(e-this.base);}i52_const(e){this.appendU8(66),this.appendLeb(e);}v128_const(e){if(0===e)this.local("v128_zero");else {if("object"!=typeof e)throw new Error("Expected v128_const arg to be 0 or a Uint8Array");{16!==e.byteLength&&mt(false,"Expected v128_const arg to be 16 bytes in size");let t=true;for(let n=0;n<16;n++)0!==e[n]&&(t=false);t?this.local("v128_zero"):(this.appendSimd(12),this.appendBytes(e));}}}defineType(e,t,n,r){if(this.functionTypes[e])throw new Error(`Function type ${e} already defined`);if(r&&this.functionTypeCount>this.permanentFunctionTypeCount)throw new Error("New permanent function types cannot be defined after non-permanent ones");let o="";for(const e in t)o+=t[e]+",";o+=n;let s=this.functionTypesByShape[o];"number"!=typeof s&&(s=this.functionTypeCount++,r?(this.permanentFunctionTypeCount++,this.permanentFunctionTypesByShape[o]=s,this.permanentFunctionTypesByIndex[s]=[t,Object.values(t).length,n]):(this.functionTypesByShape[o]=s,this.functionTypesByIndex[s]=[t,Object.values(t).length,n]));const a=[s,t,n,`(${JSON.stringify(t)}) -> ${n}`,r];return r?this.permanentFunctionTypes[e]=a:this.functionTypes[e]=a,s}generateTypeSection(){this.beginSection(1),this.appendULeb(this.functionTypeCount);for(let e=0;e<this.functionTypeCount;e++){const t=this.functionTypesByIndex[e][0],n=this.functionTypesByIndex[e][1],r=this.functionTypesByIndex[e][2];this.appendU8(96),this.appendULeb(n);for(const e in t)this.appendU8(t[e]);64!==r?(this.appendULeb(1),this.appendU8(r)):this.appendULeb(0);}this.endSection();}getImportedFunctionTable(){const e={};for(const t in this.importedFunctions){const n=this.importedFunctions[t];e[this.getCompressedName(n)]=n.func;}return e}getCompressedName(e){if(!this.compressImportNames||"number"!=typeof e.index)return e.name;let t=Cs[e.index];return "string"!=typeof t&&(Cs[e.index]=t=e.index.toString(36)),t}getImportsToEmit(){const e=[];for(const t in this.importedFunctions){const n=this.importedFunctions[t];"number"==typeof n.index&&e.push(n);}return e.sort(((e,t)=>e.index-t.index)),e}_generateImportSection(e){const t=this.getImportsToEmit();if(this.lockImports=true,false!==e)throw new Error("function table imports are disabled");const n=void 0!==this.getExceptionTag();this.beginSection(2),this.appendULeb(1+(n?1:0)+t.length+(false!==e?1:0));for(let e=0;e<t.length;e++){const n=t[e];this.appendName(n.module),this.appendName(this.getCompressedName(n)),this.appendU8(0),this.appendU8(n.typeIndex);}this.appendName("m"),this.appendName("h"),this.appendU8(2),this.appendU8(0),this.appendULeb(1),n&&(this.appendName("x"),this.appendName("e"),this.appendU8(4),this.appendU8(0),this.appendULeb(this.getTypeIndex("__cpp_exception"))),false!==e&&(this.appendName("f"),this.appendName("f"),this.appendU8(1),this.appendU8(112),this.appendU8(0),this.appendULeb(1));}defineImportedFunction(e,t,n,r,o){if(this.lockImports)throw new Error("Import section already generated");if(r&&this.importedFunctionCount>0)throw new Error("New permanent imports cannot be defined after any indexes have been assigned");const s=this.functionTypes[n];if(!s)throw new Error("No function type named "+n);if(r&&!s[4])throw new Error("A permanent import must have a permanent function type");const a=s[0],i=r?this.permanentImportedFunctions:this.importedFunctions;if("number"==typeof o&&(o=Gs().get(o)),"function"!=typeof o&&void 0!==o)throw new Error(`Value passed for imported function ${t} was not a function or valid function pointer or undefined`);return i[t]={index:void 0,typeIndex:a,module:e,name:t,func:o}}markImportAsUsed(e){const t=this.importedFunctions[e];if(!t)throw new Error("No imported function named "+e);"number"!=typeof t.index&&(t.index=this.importedFunctionCount++);}getTypeIndex(e){const t=this.functionTypes[e];if(!t)throw new Error("No type named "+e);return t[0]}defineFunction(e,t){const n={index:this.functions.length,name:e.name,typeName:e.type,typeIndex:this.getTypeIndex(e.type),export:e.export,locals:e.locals,generator:t,error:null,blob:null};return this.functions.push(n),n.export&&(this.estimatedExportBytes+=n.name.length+8),n}emitImportsAndFunctions(e){let t=0;for(let e=0;e<this.functions.length;e++){const n=this.functions[e];n.export&&t++,this.beginFunction(n.typeName,n.locals);try{n.blob=n.generator();}finally{try{n.blob||(n.blob=this.endFunction(!1));}catch(e){}}}this._generateImportSection(e),this.beginSection(3),this.appendULeb(this.functions.length);for(let e=0;e<this.functions.length;e++)this.appendULeb(this.functions[e].typeIndex);this.beginSection(7),this.appendULeb(t);for(let e=0;e<this.functions.length;e++){const t=this.functions[e];t.export&&(this.appendName(t.name),this.appendU8(0),this.appendULeb(this.importedFunctionCount+e));}this.beginSection(10),this.appendULeb(this.functions.length);for(let e=0;e<this.functions.length;e++){const t=this.functions[e];t.blob||mt(false,`expected function ${t.name} to have a body`),this.appendULeb(t.blob.length),this.appendBytes(t.blob);}this.endSection();}call_indirect(){throw new Error("call_indirect unavailable")}callImport(e){const t=this.importedFunctions[e];if(!t)throw new Error("No imported function named "+e);if("number"!=typeof t.index){if(this.lockImports)throw new Error("Import section was emitted before assigning an index to import named "+e);t.index=this.importedFunctionCount++;}this.appendU8(16),this.appendULeb(t.index);}beginSection(e){this.inSection&&this._pop(true),this.appendU8(e),this._push(),this.inSection=true;}endSection(){if(!this.inSection)throw new Error("Not in section");this.inFunction&&this.endFunction(true),this._pop(true),this.inSection=false;}_assignLocalIndices(e,t,n,r){e[127]=0,e[126]=0,e[125]=0,e[124]=0,e[123]=0;for(const n in t){const o=t[n];e[o]<=0&&r++,e[o]++;}const o=e[127],s=o+e[126],a=s+e[125],i=a+e[124];e[127]=0,e[126]=0,e[125]=0,e[124]=0,e[123]=0;for(const r in t){const c=t[r];let l,p=0;switch(c){case 127:l=0;break;case 126:l=o;break;case 125:l=s;break;case 124:l=a;break;case 123:l=i;break;default:throw new Error(`Unimplemented valtype: ${c}`)}p=e[c]+++l+n,this.locals.set(r,p);}return r}beginFunction(e,t){if(this.inFunction)throw new Error("Already in function");this._push();const n=this.functionTypes[e];this.locals.clear(),this.branchTargets.clear();let r={};const o=[127,126,125,124,123];let s=0;const a=this._assignParameterIndices(n[1]);t?s=this._assignLocalIndices(r,t,a,s):r={},this.appendULeb(s);for(let e=0;e<o.length;e++){const t=o[e],n=r[t];n&&(this.appendULeb(n),this.appendU8(t));}this.inFunction=true;}endFunction(e){if(!this.inFunction)throw new Error("Not in function");if(this.activeBlocks>0)throw new Error(`${this.activeBlocks} unclosed block(s) at end of function`);const t=this._pop(e);return this.inFunction=false,t}block(e,t){const n=this.appendU8(t||2);return e?this.appendU8(e):this.appendU8(64),this.activeBlocks++,n}endBlock(){if(this.activeBlocks<=0)throw new Error("No blocks active");this.activeBlocks--,this.appendU8(11);}arg(e,t){const n="string"==typeof e?this.locals.has(e)?this.locals.get(e):void 0:e;if("number"!=typeof n)throw new Error("No local named "+e);t&&this.appendU8(t),this.appendULeb(n);}local(e,t){const n="string"==typeof e?this.locals.has(e)?this.locals.get(e):void 0:e+this.argumentCount;if("number"!=typeof n)throw new Error("No local named "+e);t?this.appendU8(t):this.appendU8(32),this.appendULeb(n);}appendMemarg(e,t){this.appendULeb(t),this.appendULeb(e>>>0);}lea(e,t){"string"==typeof e?this.local(e):this.ptr_const(e),this.i32_const(t),this.appendU8(106);}getArrayView(e,t){if(true!==t&&this.stackSize>1)throw new Error("Jiterpreter block stack not empty");return this.stack[0].getArrayView(e)}}class Fs{constructor(){this.textBuf=new Uint8Array(1024),this.capacity=24576,this.buffer=_$1(this.capacity),this.buffer||mt(false,"Failed to allocate 24576b buffer for BlobBuilder"),K$1().fill(0,this.buffer,this.buffer+this.capacity),this.size=0,this.clear(),"function"==typeof TextEncoder&&(this.encoder=new TextEncoder);}clear(){this.size=0;}appendU8(e){if(this.size>=this.capacity)throw new Error("Buffer full");const t=this.size;return K$1()[this.buffer+this.size++]=e,t}appendU32(e){const t=this.size;return o$1.mono_jiterp_write_number_unaligned(this.buffer+this.size,e,0),this.size+=4,t}appendI32(e){const t=this.size;return o$1.mono_jiterp_write_number_unaligned(this.buffer+this.size,e,1),this.size+=4,t}appendF32(e){const t=this.size;return o$1.mono_jiterp_write_number_unaligned(this.buffer+this.size,e,2),this.size+=4,t}appendF64(e){const t=this.size;return o$1.mono_jiterp_write_number_unaligned(this.buffer+this.size,e,3),this.size+=8,t}appendBoundaryValue(e,t){if(this.size+8>=this.capacity)throw new Error("Buffer full");const n=o$1.mono_jiterp_encode_leb_signed_boundary(this.buffer+this.size,e,t);if(n<1)throw new Error(`Failed to encode ${e} bit boundary value with sign ${t}`);return this.size+=n,n}appendULeb(e){if("number"!=typeof e&&mt(false,`appendULeb expected number but got ${e}`),e>=0||mt(false,"cannot pass negative value to appendULeb"),e<127){if(this.size+1>=this.capacity)throw new Error("Buffer full");return this.appendU8(e),1}if(this.size+8>=this.capacity)throw new Error("Buffer full");const t=o$1.mono_jiterp_encode_leb52(this.buffer+this.size,e,0);if(t<1)throw new Error(`Failed to encode value '${e}' as unsigned leb`);return this.size+=t,t}appendLeb(e){if("number"!=typeof e&&mt(false,`appendLeb expected number but got ${e}`),this.size+8>=this.capacity)throw new Error("Buffer full");const t=o$1.mono_jiterp_encode_leb52(this.buffer+this.size,e,1);if(t<1)throw new Error(`Failed to encode value '${e}' as signed leb`);return this.size+=t,t}appendLebRef(e,t){if(this.size+8>=this.capacity)throw new Error("Buffer full");const n=o$1.mono_jiterp_encode_leb64_ref(this.buffer+this.size,e,t?1:0);if(n<1)throw new Error("Failed to encode value as leb");return this.size+=n,n}copyTo(e,t){if("number"!=typeof t&&(t=this.size),e.size+t>=e.capacity)throw new Error("Destination buffer full");K$1().copyWithin(e.buffer+e.size,this.buffer,this.buffer+t),e.size+=t;}appendBytes(e,t){const n=this.size,r=K$1(),o="number"!=typeof t?e.length:t;if(this.size+o>=this.capacity)throw new Error("Buffer full");return e.buffer===r.buffer?(r.copyWithin(this.buffer+n,e.byteOffset,e.byteOffset+o),this.size+=o):("number"==typeof t&&(e=new Uint8Array(e.buffer,e.byteOffset,t)),this.getArrayView(true).set(e,this.size),this.size+=e.length),n}appendName(e){let t=e.length,n=1===e.length?e.charCodeAt(0):-1;if(n>127&&(n=-1),t&&n<0)if(this.encoder)t=this.encoder.encodeInto(e,this.textBuf).written||0;else for(let n=0;n<t;n++){const t=e.charCodeAt(n);if(t>127)throw new Error("Out of range character and no TextEncoder available");this.textBuf[n]=t;}this.appendULeb(t),n>=0?this.appendU8(n):t>1&&this.appendBytes(this.textBuf,t);}getArrayView(e){return new Uint8Array(K$1().buffer,this.buffer,e?this.capacity:this.size)}}class Ps{constructor(e){this.segments=[],this.backBranchTargets=null,this.lastSegmentEnd=0,this.overheadBytes=0,this.blockStack=[],this.backDispatchOffsets=[],this.dispatchTable=new Map,this.observedBackBranchTargets=new Set,this.trace=0,this.builder=e;}initialize(e,t,n){this.segments.length=0,this.blockStack.length=0,this.startOfBody=e,this.backBranchTargets=t,this.base=this.builder.base,this.ip=this.lastSegmentStartIp=this.firstOpcodeIp=this.builder.base,this.lastSegmentEnd=0,this.overheadBytes=10,this.dispatchTable.clear(),this.observedBackBranchTargets.clear(),this.trace=n,this.backDispatchOffsets.length=0;}entry(e){this.entryIp=e;const t=o$1.mono_jiterp_get_opcode_info(676,1);return this.firstOpcodeIp=e+2*t,this.appendBlob(),1!==this.segments.length&&mt(false,"expected 1 segment"),"blob"!==this.segments[0].type&&mt(false,"expected blob"),this.entryBlob=this.segments[0],this.segments.length=0,this.overheadBytes+=9,this.backBranchTargets&&(this.overheadBytes+=20,this.overheadBytes+=this.backBranchTargets.length),this.firstOpcodeIp}appendBlob(){this.builder.current.size!==this.lastSegmentEnd&&(this.segments.push({type:"blob",ip:this.lastSegmentStartIp,start:this.lastSegmentEnd,length:this.builder.current.size-this.lastSegmentEnd}),this.lastSegmentStartIp=this.ip,this.lastSegmentEnd=this.builder.current.size,this.overheadBytes+=2);}startBranchBlock(e,t){this.appendBlob(),this.segments.push({type:"branch-block-header",ip:e,isBackBranchTarget:t}),this.overheadBytes+=1;}branch(e,t,n){t&&this.observedBackBranchTargets.add(e),this.appendBlob(),this.segments.push({type:"branch",from:this.ip,target:e,isBackward:t,branchType:n}),this.overheadBytes+=4,t&&(this.overheadBytes+=4);}jumpTable(e,t){this.appendBlob(),this.segments.push({type:"jump-table",from:this.ip,targets:e,fallthrough:t}),this.overheadBytes+=4,this.overheadBytes+=e.length,this.overheadBytes+=24;}emitBlob(e,t){const n=t.subarray(e.start,e.start+e.length);this.builder.appendBytes(n);}generate(){this.appendBlob();const e=this.builder.endFunction(false);this.builder._push(),this.builder.base=this.base,this.emitBlob(this.entryBlob,e),this.backBranchTargets&&this.builder.block(64,3);for(let e=0;e<this.segments.length;e++){const t=this.segments[e];"branch-block-header"===t.type&&this.blockStack.push(t.ip);}this.blockStack.sort(((e,t)=>e-t));for(let e=0;e<this.blockStack.length;e++)this.builder.block(64);if(this.backBranchTargets){this.backDispatchOffsets.length=0;for(let e=0;e<this.backBranchTargets.length;e++){const t=2*this.backBranchTargets[e]+this.startOfBody;this.blockStack.indexOf(t)<0||this.observedBackBranchTargets.has(t)&&(this.dispatchTable.set(t,this.backDispatchOffsets.length+1),this.backDispatchOffsets.push(t));}if(0===this.backDispatchOffsets.length)this.trace>0&&Ve$1("No back branch targets were reachable after filtering");else if(1===this.backDispatchOffsets.length)this.trace>0&&(this.backDispatchOffsets[0]===this.entryIp?Ve$1(`Exactly one back dispatch offset and it was the entry point 0x${this.entryIp.toString(16)}`):Ve$1(`Exactly one back dispatch offset and it was 0x${this.backDispatchOffsets[0].toString(16)}`)),this.builder.local("disp"),this.builder.appendU8(13),this.builder.appendULeb(this.blockStack.indexOf(this.backDispatchOffsets[0]));else {this.trace>0&&Ve$1(`${this.backDispatchOffsets.length} back branch offsets after filtering.`),this.builder.block(64),this.builder.block(64),this.builder.local("disp"),this.builder.appendU8(14),this.builder.appendULeb(this.backDispatchOffsets.length+1),this.builder.appendULeb(1);for(let e=0;e<this.backDispatchOffsets.length;e++)this.builder.appendULeb(this.blockStack.indexOf(this.backDispatchOffsets[e])+2);this.builder.appendULeb(0),this.builder.endBlock(),this.builder.appendU8(0),this.builder.endBlock();}this.backDispatchOffsets.length>0&&this.blockStack.push(0);}this.trace>1&&Ve$1(`blockStack=${this.blockStack}`);for(let t=0;t<this.segments.length;t++){const n=this.segments[t];switch(n.type){case "blob":this.emitBlob(n,e);break;case "branch-block-header":{const e=this.blockStack.indexOf(n.ip);0!==e&&mt(false,`expected ${n.ip} on top of blockStack but found it at index ${e}, top is ${this.blockStack[0]}`),this.builder.endBlock(),this.blockStack.shift();break}case "jump-table":{const e=1;this.builder.appendU8(14),this.builder.appendULeb(n.targets.length);for(const t of n.targets){const n=this.blockStack.indexOf(t);n>=0?(fa(13,1),this.builder.appendULeb(n+e)):(fa(14,1),this.trace>0&&Ve$1(`Switch target ${t} not found in block stack ${this.blockStack}`),this.builder.appendULeb(0));}const t=this.blockStack.indexOf(n.fallthrough);t>=0?(fa(13,1),this.builder.appendULeb(t+e)):(fa(14,1),this.trace>0&&Ve$1(`Switch fallthrough ${n.fallthrough} not found in block stack ${this.blockStack}`),this.builder.appendULeb(0)),this.builder.appendU8(0);break}case "branch":{const e=n.isBackward?0:n.target;let t,r=this.blockStack.indexOf(e),o=false;if(n.isBackward&&(this.dispatchTable.has(n.target)?(t=this.dispatchTable.get(n.target),this.trace>1&&Ve$1(`backward br from ${n.from.toString(16)} to ${n.target.toString(16)}: disp=${t}`),o=true):(this.trace>0&&Ve$1(`br from ${n.from.toString(16)} to ${n.target.toString(16)} failed: back branch target not in dispatch table`),r=-1)),r>=0||o){let e=0;switch(n.branchType){case 2:this.builder,n.from,void 0!==t&&(this.builder.i32_const(t),this.builder.local("disp",33)),this.builder.appendU8(12);break;case 3:this.builder.block(64,4),this.builder,n.from,void 0!==t&&(this.builder.i32_const(t),this.builder.local("disp",33)),this.builder.appendU8(12),e=1;break;case 0:void 0!==t&&(this.builder.i32_const(t),this.builder.local("disp",33)),this.builder.appendU8(12);break;case 1:void 0!==t?(this.builder.block(64,4),this.builder.i32_const(t),this.builder.local("disp",33),e=1,this.builder.appendU8(12)):this.builder.appendU8(13);break;default:throw new Error("Unimplemented branch type")}this.builder.appendULeb(e+r),e&&this.builder.endBlock(),this.trace>1&&Ve$1(`br from ${n.from.toString(16)} to ${n.target.toString(16)} breaking out ${e+r+1} level(s)`);}else {if(this.trace>0){const e=this.base;n.target>=e&&n.target<this.exitIp?Ve$1(`br from ${n.from.toString(16)} to ${n.target.toString(16)} failed (inside of trace!)`):this.trace>1&&Ve$1(`br from ${n.from.toString(16)} to ${n.target.toString(16)} failed (outside of trace 0x${e.toString(16)} - 0x${this.exitIp.toString(16)})`);}const e=1===n.branchType||3===n.branchType;e&&this.builder.block(64,4),Hs(this.builder,n.target,4),e&&this.builder.endBlock();}break}default:throw new Error("unreachable")}}return this.backBranchTargets&&(this.blockStack.length<=1||mt(false,"expected one or zero entries in the block stack at the end"),this.blockStack.length&&this.blockStack.shift(),this.builder.endBlock()),0!==this.blockStack.length&&mt(false,`expected block stack to be empty at end of function but it was ${this.blockStack}`),this.builder.ip_const(this.exitIp),this.builder.appendU8(15),this.builder.appendU8(11),this.builder._pop(false)}}let Ms;const zs={},Vs=globalThis.performance&&globalThis.performance.now?globalThis.performance.now.bind(globalThis.performance):Date.now;function Ws(e,t,n){let r;switch(n){case 633:r="prof_enter";break;case 634:r="prof_samplepoint";break;case 635:case 636:r="prof_leave";break;default:throw new Error(`Unimplemented profiler event ${n}`)}e.local("frame"),e.ptr_const(t),e.callImport(r);}function Hs(e,t,n){e.ip_const(t),e.options.countBailouts&&(e.i32_const(e.traceIndex),e.i32_const(n),e.callImport("bailout")),e.appendU8(15);}function qs(e,t,n,r){e.local("cinfo"),e.block(64,4),e.local("cinfo"),e.local("disp"),e.appendU8(54),e.appendMemarg(ta(19),0),n<=e.options.monitoringLongDistance+2&&(e.local("cinfo"),e.i32_const(n),e.appendU8(54),e.appendMemarg(ta(20),0)),e.endBlock(),e.ip_const(t),e.options.countBailouts&&(e.i32_const(e.traceIndex),e.i32_const(r),e.callImport("bailout")),e.appendU8(15);}function Gs(){if(Ms||(Ms=ct$1.getWasmIndirectFunctionTable()),!Ms)throw new Error("Module did not export the indirect function table");return Ms}function Js(e,t){t||mt(false,"Attempting to set null function into table");const n=o$1.mono_jiterp_allocate_table_entry(e);return n>0&&Gs().set(n,t),n}function Xs(e,t,n,r,o){if(r<=0)return o&&e.appendU8(26),true;if(r>=Bs)return  false;const s=o?"memop_dest":"pLocals";o&&e.local(s,33);let a=o?0:t;if(e.options.enableSimd){const t=16;for(;r>=t;)e.local(s),e.v128_const(0),e.appendSimd(11),e.appendMemarg(a,0),a+=t,r-=t;}for(;r>=8;)e.local(s),e.i52_const(0),e.appendU8(55),e.appendMemarg(a,0),a+=8,r-=8;for(;r>=1;){e.local(s),e.i32_const(0);let t=r%4;switch(t){case 0:t=4,e.appendU8(54);break;case 1:e.appendU8(58);break;case 3:case 2:t=2,e.appendU8(59);}e.appendMemarg(a,0),a+=t,r-=t;}return  true}function Qs(e,t,n){Xs(e,0,0,n,true)||(e.i32_const(t),e.i32_const(n),e.appendU8(252),e.appendU8(11),e.appendU8(0));}function Ys(e,t,n,r,o,s,a){if(r<=0)return o&&(e.appendU8(26),e.appendU8(26)),true;if(r>=Ns)return  false;o?(s=s||"memop_dest",a=a||"memop_src",e.local(a,33),e.local(s,33)):s&&a||(s=a="pLocals");let i=o?0:t,c=o?0:n;if(e.options.enableSimd){const t=16;for(;r>=t;)e.local(s),e.local(a),e.appendSimd(0,true),e.appendMemarg(c,0),e.appendSimd(11),e.appendMemarg(i,0),i+=t,c+=t,r-=t;}for(;r>=8;)e.local(s),e.local(a),e.appendU8(41),e.appendMemarg(c,0),e.appendU8(55),e.appendMemarg(i,0),i+=8,c+=8,r-=8;for(;r>=1;){let t,n,o=r%4;switch(o){case 0:o=4,t=40,n=54;break;default:case 1:o=1,t=44,n=58;break;case 3:case 2:o=2,t=46,n=59;}e.local(s),e.local(a),e.appendU8(t),e.appendMemarg(c,0),e.appendU8(n),e.appendMemarg(i,0),c+=o,i+=o,r-=o;}return  true}function Zs(e,t){return Ys(e,0,0,t,true)||(e.i32_const(t),e.appendU8(252),e.appendU8(10),e.appendU8(0),e.appendU8(0)),true}function Ks(){const e=fa(5,1);e>=Rs&&(Ve$1(`Disabling jiterpreter after ${e} failures`),ua({enableTraces:false,enableInterpEntry:false,enableJitCall:false}));}const ea={};function ta(e){const t=ea[e];return void 0===t?ea[e]=o$1.mono_jiterp_get_member_offset(e):t}function na(e){const t=Ke$1.wasmExports[e];if("function"!=typeof t)throw new Error(`raw cwrap ${e} not found`);return t}const ra={};function oa(e){let t=ra[e];return "number"!=typeof t&&(t=ra[e]=o$1.mono_jiterp_get_opcode_value_table_entry(e)),t}function sa(e,t){return [e,e,t]}let aa;function ia(){if(!o$1.mono_wasm_is_zero_page_reserved())return  false;if(true===aa)return  false;const e=te$1();for(let t=0;t<8;t++)if(0!==e[t])return  false===aa&&He$1(`Zero page optimizations are enabled but garbage appeared in memory at address ${4*t}: ${e[t]}`),aa=true,false;return aa=false,true}const ca={enableTraces:"jiterpreter-traces-enabled",enableInterpEntry:"jiterpreter-interp-entry-enabled",enableJitCall:"jiterpreter-jit-call-enabled",enableBackwardBranches:"jiterpreter-backward-branch-entries-enabled",enableCallResume:"jiterpreter-call-resume-enabled",enableWasmEh:"jiterpreter-wasm-eh-enabled",enableSimd:"jiterpreter-simd-enabled",enableAtomics:"jiterpreter-atomics-enabled",zeroPageOptimization:"jiterpreter-zero-page-optimization",cprop:"jiterpreter-constant-propagation",enableStats:"jiterpreter-stats-enabled",disableHeuristic:"jiterpreter-disable-heuristic",estimateHeat:"jiterpreter-estimate-heat",countBailouts:"jiterpreter-count-bailouts",dumpTraces:"jiterpreter-dump-traces",eliminateNullChecks:"jiterpreter-eliminate-null-checks",noExitBackwardBranches:"jiterpreter-backward-branches-enabled",directJitCalls:"jiterpreter-direct-jit-calls",minimumTraceValue:"jiterpreter-minimum-trace-value",minimumTraceHitCount:"jiterpreter-minimum-trace-hit-count",monitoringPeriod:"jiterpreter-trace-monitoring-period",monitoringShortDistance:"jiterpreter-trace-monitoring-short-distance",monitoringLongDistance:"jiterpreter-trace-monitoring-long-distance",monitoringMaxAveragePenalty:"jiterpreter-trace-monitoring-max-average-penalty",backBranchBoost:"jiterpreter-back-branch-boost",jitCallHitCount:"jiterpreter-jit-call-hit-count",jitCallFlushThreshold:"jiterpreter-jit-call-queue-flush-threshold",interpEntryHitCount:"jiterpreter-interp-entry-hit-count",interpEntryFlushThreshold:"jiterpreter-interp-entry-queue-flush-threshold",wasmBytesLimit:"jiterpreter-wasm-bytes-limit",tableSize:"jiterpreter-table-size",aotTableSize:"jiterpreter-aot-table-size",maxModuleSize:"jiterpreter-max-module-size",maxSwitchSize:"jiterpreter-max-switch-size"};let la=-1,pa={};function ua(e){for(const t in e){const n=ca[t];if(!n){He$1(`Unrecognized jiterpreter option: ${t}`);continue}const r=e[t];"boolean"==typeof r?o$1.mono_jiterp_parse_option((r?"--":"--no-")+n):"number"==typeof r?o$1.mono_jiterp_parse_option(`--${n}=${r}`):He$1(`Jiterpreter option must be a boolean or a number but was ${typeof r} '${r}'`);}}function da(e){return o$1.mono_jiterp_get_counter(e)}function fa(e,t){return o$1.mono_jiterp_modify_counter(e,t)}function _a(){const e=o$1.mono_jiterp_get_options_version();return e!==la&&(function(){pa={};for(const e in ca){const t=o$1.mono_jiterp_get_option_as_int(ca[e]);t!==Os?pa[e]=t:Ve$1(`Failed to retrieve value of option ${ca[e]}`);}}(),la=e),pa}function ma(e,t,n,r){const s=Gs(),a=t,i=a+n-1;return i<s.length||mt(false,`Last index out of range: ${i} >= ${s.length}`),s.set(a,r),o$1.mono_jiterp_initialize_table(e,a,i),t+n}let ha=false;const ga=["Unknown","InterpreterTiering","NullCheck","VtableNotInitialized","Branch","BackwardBranch","ConditionalBranch","ConditionalBackwardBranch","ComplexBranch","ArrayLoadFailed","ArrayStoreFailed","StringOperationFailed","DivideByZero","Overflow","Return","Call","Throw","AllocFailed","SpanOperationFailed","CastFailed","SafepointBranchTaken","UnboxFailed","CallDelegate","Debugging","Icall","UnexpectedRetIp","LeaveCheck","SwitchSize","SwitchTarget"],ba={2:["V128_I1_NEGATION","V128_I2_NEGATION","V128_I4_NEGATION","V128_ONES_COMPLEMENT","V128_U2_WIDEN_LOWER","V128_U2_WIDEN_UPPER","V128_I1_CREATE_SCALAR","V128_I2_CREATE_SCALAR","V128_I4_CREATE_SCALAR","V128_I8_CREATE_SCALAR","V128_I1_EXTRACT_MSB","V128_I2_EXTRACT_MSB","V128_I4_EXTRACT_MSB","V128_I8_EXTRACT_MSB","V128_I1_CREATE","V128_I2_CREATE","V128_I4_CREATE","V128_I8_CREATE","SplatX1","SplatX2","SplatX4","SplatX8","NegateD1","NegateD2","NegateD4","NegateD8","NegateR4","NegateR8","SqrtR4","SqrtR8","CeilingR4","CeilingR8","FloorR4","FloorR8","TruncateR4","TruncateR8","RoundToNearestR4","RoundToNearestR8","NotANY","AnyTrueANY","AllTrueD1","AllTrueD2","AllTrueD4","AllTrueD8","PopCountU1","BitmaskD1","BitmaskD2","BitmaskD4","BitmaskD8","AddPairwiseWideningI1","AddPairwiseWideningU1","AddPairwiseWideningI2","AddPairwiseWideningU2","AbsI1","AbsI2","AbsI4","AbsI8","AbsR4","AbsR8","ConvertToSingleI4","ConvertToSingleU4","ConvertToSingleR8","ConvertToDoubleLowerI4","ConvertToDoubleLowerU4","ConvertToDoubleLowerR4","ConvertToInt32SaturateR4","ConvertToUInt32SaturateR4","ConvertToInt32SaturateR8","ConvertToUInt32SaturateR8","SignExtendWideningLowerD1","SignExtendWideningLowerD2","SignExtendWideningLowerD4","SignExtendWideningUpperD1","SignExtendWideningUpperD2","SignExtendWideningUpperD4","ZeroExtendWideningLowerD1","ZeroExtendWideningLowerD2","ZeroExtendWideningLowerD4","ZeroExtendWideningUpperD1","ZeroExtendWideningUpperD2","ZeroExtendWideningUpperD4","LoadVector128ANY","LoadScalarVector128X4","LoadScalarVector128X8","LoadScalarAndSplatVector128X1","LoadScalarAndSplatVector128X2","LoadScalarAndSplatVector128X4","LoadScalarAndSplatVector128X8","LoadWideningVector128I1","LoadWideningVector128U1","LoadWideningVector128I2","LoadWideningVector128U2","LoadWideningVector128I4","LoadWideningVector128U4"],3:["V128_I1_ADD","V128_I2_ADD","V128_I4_ADD","V128_R4_ADD","V128_I1_SUB","V128_I2_SUB","V128_I4_SUB","V128_R4_SUB","V128_BITWISE_AND","V128_BITWISE_OR","V128_BITWISE_EQUALITY","V128_BITWISE_INEQUALITY","V128_R4_FLOAT_EQUALITY","V128_R8_FLOAT_EQUALITY","V128_EXCLUSIVE_OR","V128_I1_MULTIPLY","V128_I2_MULTIPLY","V128_I4_MULTIPLY","V128_R4_MULTIPLY","V128_R4_DIVISION","V128_I1_LEFT_SHIFT","V128_I2_LEFT_SHIFT","V128_I4_LEFT_SHIFT","V128_I8_LEFT_SHIFT","V128_I1_RIGHT_SHIFT","V128_I2_RIGHT_SHIFT","V128_I4_RIGHT_SHIFT","V128_I1_URIGHT_SHIFT","V128_I2_URIGHT_SHIFT","V128_I4_URIGHT_SHIFT","V128_I8_URIGHT_SHIFT","V128_U1_NARROW","V128_U1_GREATER_THAN","V128_I1_LESS_THAN","V128_U1_LESS_THAN","V128_I2_LESS_THAN","V128_I1_EQUALS","V128_I2_EQUALS","V128_I4_EQUALS","V128_R4_EQUALS","V128_I8_EQUALS","V128_I1_EQUALS_ANY","V128_I2_EQUALS_ANY","V128_I4_EQUALS_ANY","V128_I8_EQUALS_ANY","V128_AND_NOT","V128_U2_LESS_THAN_EQUAL","V128_I1_SHUFFLE","V128_I2_SHUFFLE","V128_I4_SHUFFLE","V128_I8_SHUFFLE","ExtractScalarI1","ExtractScalarU1","ExtractScalarI2","ExtractScalarU2","ExtractScalarD4","ExtractScalarD8","ExtractScalarR4","ExtractScalarR8","SwizzleD1","AddD1","AddD2","AddD4","AddD8","AddR4","AddR8","SubtractD1","SubtractD2","SubtractD4","SubtractD8","SubtractR4","SubtractR8","MultiplyD2","MultiplyD4","MultiplyD8","MultiplyR4","MultiplyR8","DivideR4","DivideR8","DotI2","ShiftLeftD1","ShiftLeftD2","ShiftLeftD4","ShiftLeftD8","ShiftRightArithmeticD1","ShiftRightArithmeticD2","ShiftRightArithmeticD4","ShiftRightArithmeticD8","ShiftRightLogicalD1","ShiftRightLogicalD2","ShiftRightLogicalD4","ShiftRightLogicalD8","AndANY","AndNotANY","OrANY","XorANY","CompareEqualD1","CompareEqualD2","CompareEqualD4","CompareEqualD8","CompareEqualR4","CompareEqualR8","CompareNotEqualD1","CompareNotEqualD2","CompareNotEqualD4","CompareNotEqualD8","CompareNotEqualR4","CompareNotEqualR8","CompareLessThanI1","CompareLessThanU1","CompareLessThanI2","CompareLessThanU2","CompareLessThanI4","CompareLessThanU4","CompareLessThanI8","CompareLessThanR4","CompareLessThanR8","CompareLessThanOrEqualI1","CompareLessThanOrEqualU1","CompareLessThanOrEqualI2","CompareLessThanOrEqualU2","CompareLessThanOrEqualI4","CompareLessThanOrEqualU4","CompareLessThanOrEqualI8","CompareLessThanOrEqualR4","CompareLessThanOrEqualR8","CompareGreaterThanI1","CompareGreaterThanU1","CompareGreaterThanI2","CompareGreaterThanU2","CompareGreaterThanI4","CompareGreaterThanU4","CompareGreaterThanI8","CompareGreaterThanR4","CompareGreaterThanR8","CompareGreaterThanOrEqualI1","CompareGreaterThanOrEqualU1","CompareGreaterThanOrEqualI2","CompareGreaterThanOrEqualU2","CompareGreaterThanOrEqualI4","CompareGreaterThanOrEqualU4","CompareGreaterThanOrEqualI8","CompareGreaterThanOrEqualR4","CompareGreaterThanOrEqualR8","ConvertNarrowingSaturateSignedI2","ConvertNarrowingSaturateSignedI4","ConvertNarrowingSaturateUnsignedI2","ConvertNarrowingSaturateUnsignedI4","MultiplyWideningLowerI1","MultiplyWideningLowerI2","MultiplyWideningLowerI4","MultiplyWideningLowerU1","MultiplyWideningLowerU2","MultiplyWideningLowerU4","MultiplyWideningUpperI1","MultiplyWideningUpperI2","MultiplyWideningUpperI4","MultiplyWideningUpperU1","MultiplyWideningUpperU2","MultiplyWideningUpperU4","AddSaturateI1","AddSaturateU1","AddSaturateI2","AddSaturateU2","SubtractSaturateI1","SubtractSaturateU1","SubtractSaturateI2","SubtractSaturateU2","MultiplyRoundedSaturateQ15I2","MinI1","MinI2","MinI4","MinU1","MinU2","MinU4","MaxI1","MaxI2","MaxI4","MaxU1","MaxU2","MaxU4","AverageRoundedU1","AverageRoundedU2","MinR4","MinR8","MaxR4","MaxR8","PseudoMinR4","PseudoMinR8","PseudoMaxR4","PseudoMaxR8","StoreANY"],4:["V128_CONDITIONAL_SELECT","ReplaceScalarD1","ReplaceScalarD2","ReplaceScalarD4","ReplaceScalarD8","ReplaceScalarR4","ReplaceScalarR8","ShuffleD1","BitwiseSelectANY","LoadScalarAndInsertX1","LoadScalarAndInsertX2","LoadScalarAndInsertX4","LoadScalarAndInsertX8","StoreSelectedScalarX1","StoreSelectedScalarX2","StoreSelectedScalarX4","StoreSelectedScalarX8"]},ya={13:[65,0],14:[65,1]},wa={456:168,462:174,457:170,463:176},ka={508:[69,40,54],428:[106,40,54],430:[107,40,54],432:[107,40,54],436:[115,40,54],429:[124,41,55],431:[125,41,55],433:[125,41,55],437:[133,41,55],511:[106,40,54],515:[108,40,54],513:[124,41,55],517:[126,41,55],434:[140,42,56],435:[154,43,57],464:[178,40,56],467:[183,40,57],438:[184,40,57],465:[180,41,56],468:[185,41,57],439:[186,41,57],469:[187,42,57],466:[182,43,56],460:[1,52,55],461:[1,53,55],444:[113,40,54],452:[113,40,54],440:[117,40,54],448:[117,40,54],445:[113,41,54],453:[113,41,54],441:[117,41,54],449:[117,41,54],525:[116,40,54],526:[134,41,55],527:[117,40,54],528:[135,41,55],523:[118,40,54],524:[136,41,55],640:[119,40,54],641:[137,41,55],642:[120,40,54],643:[138,41,55],644:[103,40,54],646:[104,40,54],648:[105,40,54],645:[121,41,55],647:[122,41,55],649:[123,41,55],512:[106,40,54],516:[108,40,54],514:[124,41,55],518:[126,41,55],519:[113,40,54],520:[113,40,54],521:[114,40,54],522:[114,40,54]},Sa={394:187,395:1,398:187,399:1,402:187,403:1,406:187,407:1,412:187,413:1,416:187,417:1,426:187,427:1,420:187,421:1,65536:187,65537:187,65535:187,65539:1,65540:1,65538:1},va={344:[106,40,54],362:[106,40,54],364:[106,40,54],348:[107,40,54],352:[108,40,54],366:[108,40,54],368:[108,40,54],356:[109,40,54],360:[110,40,54],380:[111,40,54],384:[112,40,54],374:[113,40,54],376:[114,40,54],378:[115,40,54],388:[116,40,54],390:[117,40,54],386:[118,40,54],345:[124,41,55],349:[125,41,55],353:[126,41,55],357:[127,41,55],381:[129,41,55],361:[128,41,55],385:[130,41,55],375:[131,41,55],377:[132,41,55],379:[133,41,55],389:[134,41,55],391:[135,41,55],387:[136,41,55],346:[146,42,56],350:[147,42,56],354:[148,42,56],358:[149,42,56],347:[160,43,57],351:[161,43,57],355:[162,43,57],359:[163,43,57],392:[70,40,54],396:[71,40,54],414:[72,40,54],400:[74,40,54],418:[76,40,54],404:[78,40,54],424:[73,40,54],410:[75,40,54],422:[77,40,54],408:[79,40,54],393:[81,41,54],397:[82,41,54],415:[83,41,54],401:[85,41,54],419:[87,41,54],405:[89,41,54],425:[84,41,54],411:[86,41,54],423:[88,41,54],409:[90,41,54]},Ua={187:392,207:396,195:400,215:410,199:414,223:424,191:404,211:408,203:418,219:422,231:[392,false,true],241:[396,false,true],235:[400,false,true],245:[410,false,true],237:[414,false,true],249:[424,false,true],233:[404,false,true],243:[408,false,true],239:[418,false,true],247:[422,false,true],251:[392,65,true],261:[396,65,true],255:[400,65,true],265:[410,65,true],257:[414,65,true],269:[424,65,true],253:[404,65,true],263:[408,65,true],259:[418,65,true],267:[422,65,true],188:393,208:397,196:401,216:411,200:415,224:425,192:405,212:409,204:419,220:423,252:[393,66,true],256:[401,66,true],266:[411,66,true],258:[415,66,true],270:[425,66,true],254:[405,66,true],264:[409,66,true],260:[419,66,true],268:[423,66,true],189:394,209:65535,197:402,217:412,201:416,225:426,193:406,213:65536,205:420,221:65537,190:395,210:65538,198:403,218:413,202:417,226:427,194:407,214:65539,206:421,222:65540},Ta={599:[true,false,159],626:[true,true,145],586:[true,false,155],613:[true,true,141],592:[true,false,156],619:[true,true,142],603:[true,false,153],630:[true,true,139],581:[true,false,"acos"],608:[true,true,"acosf"],582:[true,false,"acosh"],609:[true,true,"acoshf"],587:[true,false,"cos"],614:[true,true,"cosf"],579:[true,false,"asin"],606:[true,true,"asinf"],580:[true,false,"asinh"],607:[true,true,"asinhf"],598:[true,false,"sin"],625:[true,true,"sinf"],583:[true,false,"atan"],610:[true,true,"atanf"],584:[true,false,"atanh"],611:[true,true,"atanhf"],601:[true,false,"tan"],628:[true,true,"tanf"],588:[true,false,"cbrt"],615:[true,true,"cbrtf"],590:[true,false,"exp"],617:[true,true,"expf"],593:[true,false,"log"],620:[true,true,"logf"],594:[true,false,"log2"],621:[true,true,"log2f"],595:[true,false,"log10"],622:[true,true,"log10f"],604:[false,false,164],631:[false,true,150],605:[false,false,165],632:[false,true,151],585:[false,false,"atan2"],612:[false,true,"atan2f"],596:[false,false,"pow"],623:[false,true,"powf"],383:[false,false,"fmod"],382:[false,true,"fmodf"]},Ea={560:[67,0,0],561:[67,192,0],562:[68,0,1],563:[68,193,1],564:[65,0,2],565:[66,0,3]},xa={566:[74,0,0],567:[74,192,0],568:[75,0,1],569:[75,193,1],570:[72,0,2],571:[73,0,3]},Ia={653:1,654:2,655:4,656:8},Aa={653:44,654:46,655:40,656:41},ja={653:58,654:59,655:54,656:55},$a=new Set([20,21,22,23,24,25,26,27,28,29,30,80,81,82,83,84,85,86,87,88,89,90,91]),La={51:[16,54],52:[16,54],53:[8,54],54:[8,54],55:[4,54],57:[4,56],56:[2,55],58:[2,57]},Ra={1:[16,40],2:[8,40],3:[4,40],5:[4,42],4:[2,41],6:[2,43]},Ba=new Set([81,84,85,86,87,82,83,88,89,90,91,92,93]),Na={13:[16],14:[8],15:[4],16:[2]},Oa={10:100,11:132,12:164,13:196,45:100,46:132,47:164,48:196},Ca={6:[44,23],7:[46,26],8:[40,28],9:[41,30]};function Da(e,t){return O$1(e+2*t)}function Fa(e,t){return z$1(e+2*t)}function Pa(e,t){return P$1(e+2*t)}function Ma(e,t){return F$1(e+2*t)}function za(e){return P$1(e+ta(4))}function Va(e,t){const n=P$1(za(e)+ta(5));return P$1(n+t*bc)}function Wa(e,t){const n=P$1(za(e)+ta(12));return P$1(n+t*bc)}function Ha(e,t,n){if(!n)return  false;for(let r=0;r<n.length;r++)if(2*n[r]+t===e)return  true;return  false}const qa=new Map;function Ga(e,t){if(!li(e,t))return qa.get(t)}function Ja(e,t){const n=Ga(e,t);if(void 0!==n)switch(n.type){case "i32":case "v128":return n.value}}function Xa(e,t){try{let n=o$1.mono_jiterp_get_opcode_info(t,1);return 271===t&&(n=4+2*Pa(e,2)),n}catch(n){throw He$1(`Found invalid opcode ${t} at ip ${e}`),n}}const Qa=new Map;let Ya=-1;function Za(){Ya=-1,Qa.clear(),qa.clear();}function Ka(e){Ya===e&&(Ya=-1),Qa.delete(e),qa.delete(e);}function ei(e,t){for(let n=0;n<t;n+=1)Ka(e+n);}function ti(e,t,n){e.cfg.startBranchBlock(t,n);}function ni(e,t,n){let r=0;switch(e%16==0?r=4:e%8==0?r=3:e%4==0?r=2:e%2==0&&(r=1),t){case 253:r=0===n||11===n?Math.min(r,4):0;break;case 41:case 43:case 55:case 57:r=Math.min(r,3);break;case 52:case 53:case 62:case 40:case 42:case 54:case 56:r=Math.min(r,2);break;case 50:case 51:case 46:case 47:case 61:case 59:r=Math.min(r,1);break;default:r=0;}return r}function ri(e,t,n,r,o){if(e.options.cprop&&40===n){const n=Ga(e,t);if(n)switch(n.type){case "i32":return !(o&&0===n.value||(r||e.i32_const(n.value),0));case "ldloca":return r||ai(e,n.offset,0),true}}return  false}function oi(e,t,n,r){if(ri(e,t,n,false))return;if(e.local("pLocals"),n>=40||mt(false,`Expected load opcode but got ${n}`),e.appendU8(n),void 0!==r)e.appendULeb(r);else if(253===n)throw new Error("PREFIX_simd ldloc without a simdOpcode");const o=ni(t,n,r);e.appendMemarg(t,o);}function si(e,t,n,r){n>=54||mt(false,`Expected store opcode but got ${n}`),e.appendU8(n),void 0!==r&&e.appendULeb(r);const o=ni(t>>>=0,n,r);e.appendMemarg(t,o),Ka(t),void 0!==r&&Ka(t+8);}function ai(e,t,n){n>0&&ei(t,n),e.lea("pLocals",t);}function ii(e,t,n,r){ei(t,r),Xs(e,t,0,r,false)||(ai(e,t,r),Qs(e,n,r));}function ci(e,t,n,r){if(ei(t,r),Ys(e,t,n,r,false))return  true;ai(e,t,r),ai(e,n,0),Zs(e,r);}function li(e,t){return 0!==o$1.mono_jiterp_is_imethod_var_address_taken(za(e.frame),t)}function pi(e,t,n,r){if(e.allowNullCheckOptimization&&Qa.has(t)&&!li(e,t))return fa(7,1),void(Ya===t?r&&e.local("cknull_ptr"):(oi(e,t,40),e.local("cknull_ptr",r?34:33),Ya=t));oi(e,t,40),e.local("cknull_ptr",34),e.appendU8(69),e.block(64,4),Hs(e,n,2),e.endBlock(),r&&e.local("cknull_ptr"),e.allowNullCheckOptimization&&!li(e,t)?(Qa.set(t,n),Ya=t):Ya=-1;}function ui(e,t,n){let r,s=54;const a=ya[n];if(a)e.local("pLocals"),e.appendU8(a[0]),r=a[1],e.appendLeb(r);else switch(n){case 15:e.local("pLocals"),r=Fa(t,2),e.i32_const(r);break;case 16:e.local("pLocals"),r=Ma(t,2),e.i32_const(r);break;case 17:e.local("pLocals"),e.i52_const(0),s=55;break;case 19:e.local("pLocals"),e.appendU8(66),e.appendLebRef(t+4,true),s=55;break;case 18:e.local("pLocals"),e.i52_const(Fa(t,2)),s=55;break;case 20:e.local("pLocals"),e.appendU8(67),e.appendF32(function(e,t){return n=e+2*t,o$1.mono_wasm_get_f32_unaligned(n);var n;}(t,2)),s=56;break;case 21:e.local("pLocals"),e.appendU8(68),e.appendF64(function(e,t){return n=e+2*t,o$1.mono_wasm_get_f64_unaligned(n);var n;}(t,2)),s=57;break;default:return  false}e.appendU8(s);const i=Da(t,1);return e.appendMemarg(i,2),Ka(i),"number"==typeof r?qa.set(i,{type:"i32",value:r}):qa.delete(i),true}function di(e,t,n){let r=40,o=54;switch(n){case 74:r=44;break;case 75:r=45;break;case 76:r=46;break;case 77:r=47;break;case 78:r=45,o=58;break;case 79:r=47,o=59;break;case 80:break;case 81:r=41,o=55;break;case 82:{const n=Da(t,3);return ci(e,Da(t,1),Da(t,2),n),true}case 83:return ci(e,Da(t,1),Da(t,2),8),ci(e,Da(t,3),Da(t,4),8),true;case 84:return ci(e,Da(t,1),Da(t,2),8),ci(e,Da(t,3),Da(t,4),8),ci(e,Da(t,5),Da(t,6),8),true;case 85:return ci(e,Da(t,1),Da(t,2),8),ci(e,Da(t,3),Da(t,4),8),ci(e,Da(t,5),Da(t,6),8),ci(e,Da(t,7),Da(t,8),8),true;default:return  false}return e.local("pLocals"),oi(e,Da(t,2),r),si(e,Da(t,1),o),true}function fi(e,t,n,r){const o=r>=23&&r<=36||r>=50&&r<=60,s=Da(n,o?2:1),a=Da(n,3),i=Da(n,o?1:2),c=e.allowNullCheckOptimization&&Qa.has(s)&&!li(e,s);36!==r&&45!==r&&pi(e,s,n,false);let l=54,p=40;switch(r){case 23:p=44;break;case 24:p=45;break;case 25:p=46;break;case 26:p=47;break;case 31:case 41:case 27:break;case 43:case 29:p=42,l=56;break;case 44:case 30:p=43,l=57;break;case 37:case 38:l=58;break;case 39:case 40:l=59;break;case 28:case 42:p=41,l=55;break;case 45:return c||e.block(),e.local("pLocals"),e.i32_const(a),e.i32_const(s),e.i32_const(i),e.callImport("stfld_o"),c?(e.appendU8(26),fa(7,1)):(e.appendU8(13),e.appendULeb(0),Hs(e,n,2),e.endBlock()),true;case 32:{const t=Da(n,4);return ai(e,i,t),e.local("cknull_ptr"),0!==a&&(e.i32_const(a),e.appendU8(106)),Zs(e,t),true}case 46:{const r=Va(t,Da(n,4));return e.local("cknull_ptr"),0!==a&&(e.i32_const(a),e.appendU8(106)),ai(e,i,0),e.ptr_const(r),e.callImport("value_copy"),true}case 47:{const t=Da(n,4);return e.local("cknull_ptr"),0!==a&&(e.i32_const(a),e.appendU8(106)),ai(e,i,0),Zs(e,t),true}case 36:case 35:return e.local("pLocals"),oi(e,s,40),0!==a&&(e.i32_const(a),e.appendU8(106)),si(e,i,l),true;default:return  false}return o&&e.local("pLocals"),e.local("cknull_ptr"),o?(e.appendU8(p),e.appendMemarg(a,0),si(e,i,l),true):(oi(e,i,p),e.appendU8(l),e.appendMemarg(a,0),true)}function _i(e,t,n,r){const o=r>=23&&r<=36||r>=50&&r<=60,s=Da(n,1),a=Va(t,Da(n,2)),i=Va(t,Da(n,3));!function(e,t,n){e.block(),e.ptr_const(t),e.appendU8(45),e.appendMemarg(ta(0),0),e.appendU8(13),e.appendULeb(0),Hs(e,n,3),e.endBlock();}(e,a,n);let c=54,l=40;switch(r){case 50:l=44;break;case 51:l=45;break;case 52:l=46;break;case 53:l=47;break;case 58:case 65:case 54:break;case 67:case 56:l=42,c=56;break;case 68:case 57:l=43,c=57;break;case 61:case 62:c=58;break;case 63:case 64:c=59;break;case 55:case 66:l=41,c=55;break;case 69:return e.ptr_const(i),ai(e,s,0),e.callImport("copy_ptr"),true;case 59:{const t=Da(n,4);return ai(e,s,t),e.ptr_const(i),Zs(e,t),true}case 72:return e.local("pLocals"),e.ptr_const(i),si(e,s,c),true;default:return  false}return o?(e.local("pLocals"),e.ptr_const(i),e.appendU8(l),e.appendMemarg(0,0),si(e,s,c),true):(e.ptr_const(i),oi(e,s,l),e.appendU8(c),e.appendMemarg(0,0),true)}function mi(e,t,n){let r,o,s,a,i="math_lhs32",c="math_rhs32",l=false;const p=Sa[n];if(p){e.local("pLocals");const r=1==p;return oi(e,Da(t,2),r?43:42),r||e.appendU8(p),oi(e,Da(t,3),r?43:42),r||e.appendU8(p),e.i32_const(n),e.callImport("relop_fp"),si(e,Da(t,1),54),true}switch(n){case 382:case 383:return ki(e,t,n);default:if(a=va[n],!a)return  false;a.length>3?(r=a[1],o=a[2],s=a[3]):(r=o=a[1],s=a[2]);}switch(n){case 356:case 357:case 360:case 361:case 380:case 381:case 384:case 385:{const s=361===n||385===n||357===n||381===n;i=s?"math_lhs64":"math_lhs32",c=s?"math_rhs64":"math_rhs32",e.block(),oi(e,Da(t,2),r),e.local(i,33),oi(e,Da(t,3),o),e.local(c,34),l=true,s&&(e.appendU8(80),e.appendU8(69)),e.appendU8(13),e.appendULeb(0),Hs(e,t,12),e.endBlock(),356!==n&&380!==n&&357!==n&&381!==n||(e.block(),e.local(c),s?e.i52_const(-1):e.i32_const(-1),e.appendU8(s?82:71),e.appendU8(13),e.appendULeb(0),e.local(i),e.appendU8(s?66:65),e.appendBoundaryValue(s?64:32,-1),e.appendU8(s?82:71),e.appendU8(13),e.appendULeb(0),Hs(e,t,13),e.endBlock());break}case 362:case 364:case 366:case 368:oi(e,Da(t,2),r),e.local(i,34),oi(e,Da(t,3),o),e.local(c,34),e.i32_const(n),e.callImport(364===n||368===n?"ckovr_u4":"ckovr_i4"),e.block(64,4),Hs(e,t,13),e.endBlock(),l=true;}return e.local("pLocals"),l?(e.local(i),e.local(c)):(oi(e,Da(t,2),r),oi(e,Da(t,3),o)),e.appendU8(a[0]),si(e,Da(t,1),s),true}function hi(e,t,n){const r=ka[n];if(!r)return  false;const o=r[1],s=r[2];switch((n<472||n>507)&&e.local("pLocals"),n){case 428:case 430:oi(e,Da(t,2),o),e.i32_const(1);break;case 432:e.i32_const(0),oi(e,Da(t,2),o);break;case 436:oi(e,Da(t,2),o),e.i32_const(-1);break;case 444:case 445:oi(e,Da(t,2),o),41===o&&e.appendU8(167),e.i32_const(255);break;case 452:case 453:oi(e,Da(t,2),o),41===o&&e.appendU8(167),e.i32_const(65535);break;case 440:case 441:oi(e,Da(t,2),o),41===o&&e.appendU8(167),e.i32_const(24),e.appendU8(116),e.i32_const(24);break;case 448:case 449:oi(e,Da(t,2),o),41===o&&e.appendU8(167),e.i32_const(16),e.appendU8(116),e.i32_const(16);break;case 429:case 431:oi(e,Da(t,2),o),e.i52_const(1);break;case 433:e.i52_const(0),oi(e,Da(t,2),o);break;case 437:oi(e,Da(t,2),o),e.i52_const(-1);break;case 511:case 515:case 519:case 521:case 525:case 527:case 523:case 640:case 642:oi(e,Da(t,2),o),e.i32_const(Fa(t,3));break;case 512:case 516:case 520:case 522:oi(e,Da(t,2),o),e.i32_const(Ma(t,3));break;case 513:case 517:case 526:case 528:case 524:case 641:case 643:oi(e,Da(t,2),o),e.i52_const(Fa(t,3));break;case 514:case 518:oi(e,Da(t,2),o),e.i52_const(Ma(t,3));break;default:oi(e,Da(t,2),o);}return 1!==r[0]&&e.appendU8(r[0]),si(e,Da(t,1),s),true}function gi(e,t,n,r){const o=133===r?t+6:t+8,s=Wa(n,O$1(o-2));e.local("pLocals"),e.ptr_const(o),e.appendU8(54),e.appendMemarg(s,0),e.callHandlerReturnAddresses.push(o);}function bi(e,t){const n=o$1.mono_jiterp_get_opcode_info(t,4),r=e+2+2*o$1.mono_jiterp_get_opcode_info(t,2);let s;switch(n){case 7:s=F$1(r);break;case 8:s=z$1(r);break;case 17:s=z$1(r+2);break;default:return}return s}function yi(e,t,n,r){const s=r>=227&&r<=270,a=bi(t,r);if("number"!=typeof a)return  false;switch(r){case 132:case 133:case 128:case 129:{const s=132===r||133===r,i=t+2*a;return a<=0?e.backBranchOffsets.indexOf(i)>=0?(e.backBranchTraceLevel>1&&Ve$1(`0x${t.toString(16)} performing backward branch to 0x${i.toString(16)}`),s&&gi(e,t,n,r),e.cfg.branch(i,true,0),fa(9,1),true):(i<e.cfg.entryIp?(e.backBranchTraceLevel>1||e.cfg.trace>1)&&Ve$1(`0x${t.toString(16)} ${Ls(r)} target 0x${i.toString(16)} before start of trace`):(e.backBranchTraceLevel>0||e.cfg.trace>0)&&Ve$1(`0x${t.toString(16)} ${Ls(r)} target 0x${i.toString(16)} not found in list `+e.backBranchOffsets.map((e=>"0x"+e.toString(16))).join(", ")),o$1.mono_jiterp_boost_back_branch_target(i),Hs(e,i,5),fa(10,1),true):(e.branchTargets.add(i),s&&gi(e,t,n,r),e.cfg.branch(i,false,0),true)}case 145:case 143:case 229:case 227:case 146:case 144:{const n=146===r||144===r;oi(e,Da(t,1),n?41:40),143===r||227===r?e.appendU8(69):144===r?e.appendU8(80):146===r&&(e.appendU8(80),e.appendU8(69));break}default:if(void 0===Ua[r])throw new Error(`Unsupported relop branch opcode: ${Ls(r)}`);if(4!==o$1.mono_jiterp_get_opcode_info(r,1))throw new Error(`Unsupported long branch opcode: ${Ls(r)}`)}const i=t+2*a;return a<0?e.backBranchOffsets.indexOf(i)>=0?(e.backBranchTraceLevel>1&&Ve$1(`0x${t.toString(16)} performing conditional backward branch to 0x${i.toString(16)}`),e.cfg.branch(i,true,s?3:1),fa(9,1)):(i<e.cfg.entryIp?(e.backBranchTraceLevel>1||e.cfg.trace>1)&&Ve$1(`0x${t.toString(16)} ${Ls(r)} target 0x${i.toString(16)} before start of trace`):(e.backBranchTraceLevel>0||e.cfg.trace>0)&&Ve$1(`0x${t.toString(16)} ${Ls(r)} target 0x${i.toString(16)} not found in list `+e.backBranchOffsets.map((e=>"0x"+e.toString(16))).join(", ")),o$1.mono_jiterp_boost_back_branch_target(i),e.block(64,4),Hs(e,i,5),e.endBlock(),fa(10,1)):(e.branchTargets.add(i),e.cfg.branch(i,false,s?3:1)),true}function wi(e,t,n,r){const o=Ua[r];if(!o)return  false;const s=Array.isArray(o)?o[0]:o,a=va[s],i=Sa[s];if(!a&&!i)return  false;const c=a?a[1]:1===i?43:42;return oi(e,Da(t,1),c),a||1===i||e.appendU8(i),Array.isArray(o)&&o[1]?(e.appendU8(o[1]),e.appendLeb(Fa(t,2))):oi(e,Da(t,2),c),a||1==i||e.appendU8(i),a?e.appendU8(a[0]):(e.i32_const(s),e.callImport("relop_fp")),yi(e,t,n,r)}function ki(e,t,n){let r,o,s,a;const i=Da(t,1),c=Da(t,2),l=Da(t,3),p=Ta[n];if(!p)return  false;if(r=p[0],o=p[1],"string"==typeof p[2]?s=p[2]:a=p[2],e.local("pLocals"),r){if(oi(e,c,o?42:43),a)e.appendU8(a);else {if(!s)throw new Error("internal error");e.callImport(s);}return si(e,i,o?56:57),true}if(oi(e,c,o?42:43),oi(e,l,o?42:43),a)e.appendU8(a);else {if(!s)throw new Error("internal error");e.callImport(s);}return si(e,i,o?56:57),true}function Si(e,t,n){const r=n>=87&&n<=112,o=n>=107&&n<=112,s=n>=95&&n<=106||n>=120&&n<=127||o,a=n>=101&&n<=106||n>=124&&n<=127||o;let i,c,l=-1,p=0,u=1;o?(i=Da(t,1),c=Da(t,2),l=Da(t,3),p=Fa(t,4),u=Fa(t,5)):s?a?r?(i=Da(t,1),c=Da(t,2),p=Fa(t,3)):(i=Da(t,2),c=Da(t,1),p=Fa(t,3)):r?(i=Da(t,1),c=Da(t,2),l=Da(t,3)):(i=Da(t,3),c=Da(t,1),l=Da(t,2)):r?(c=Da(t,2),i=Da(t,1)):(c=Da(t,1),i=Da(t,2));let d,f=54;switch(n){case 87:case 95:case 101:case 107:d=44;break;case 88:case 96:case 102:case 108:d=45;break;case 89:case 97:case 103:case 109:d=46;break;case 90:case 98:case 104:case 110:d=47;break;case 113:case 120:case 124:d=40,f=58;break;case 114:case 121:case 125:d=40,f=59;break;case 91:case 99:case 105:case 111:case 115:case 122:case 126:case 119:d=40;break;case 93:case 117:d=42,f=56;break;case 94:case 118:d=43,f=57;break;case 92:case 100:case 106:case 112:case 116:case 123:case 127:d=41,f=55;break;default:return  false}const _=ri(e,c,40,true,true);return _||pi(e,c,t,false),r?(e.local("pLocals"),_?mt(ri(e,c,40,false,true),"Unknown jiterpreter cprop failure"):e.local("cknull_ptr"),o?(oi(e,l,40),0!==p&&(e.i32_const(p),e.appendU8(106),p=0),1!==u&&(e.i32_const(u),e.appendU8(108)),e.appendU8(106)):s&&l>=0?(oi(e,l,40),e.appendU8(106)):p<0&&(e.i32_const(p),e.appendU8(106),p=0),e.appendU8(d),e.appendMemarg(p,0),si(e,i,f)):119===n?(_?mt(ri(e,c,40,false,true),"Unknown jiterpreter cprop failure"):e.local("cknull_ptr"),ai(e,i,0),e.callImport("copy_ptr")):(_?mt(ri(e,c,40,false,true),"Unknown jiterpreter cprop failure"):e.local("cknull_ptr"),s&&l>=0?(oi(e,l,40),e.appendU8(106)):p<0&&(e.i32_const(p),e.appendU8(106),p=0),oi(e,i,d),e.appendU8(f),e.appendMemarg(p,0)),true}function vi(e,t,n,r,o){e.block(),oi(e,r,40),e.local("index",34);let s="cknull_ptr";e.options.zeroPageOptimization&&ia()?(fa(8,1),oi(e,n,40),s="src_ptr",e.local(s,34)):pi(e,n,t,true),e.appendU8(40),e.appendMemarg(ta(9),2),e.appendU8(73),e.appendU8(13),e.appendULeb(0),Hs(e,t,9),e.endBlock(),e.local(s),e.i32_const(ta(1)),e.appendU8(106),e.local("index"),1!=o&&(e.i32_const(o),e.appendU8(108)),e.appendU8(106);}function Ui(e,t,n,r){const o=r<=328&&r>=315||341===r,s=Da(n,o?2:1),a=Da(n,o?1:3),i=Da(n,o?3:2);let c,l,p=54;switch(r){case 341:return e.local("pLocals"),pi(e,s,n,true),e.appendU8(40),e.appendMemarg(ta(9),2),si(e,a,54),true;case 326:return e.local("pLocals"),l=Da(n,4),vi(e,n,s,i,l),si(e,a,54),true;case 337:return e.block(),oi(e,Da(n,1),40),oi(e,Da(n,2),40),oi(e,Da(n,3),40),e.callImport("stelemr_tc"),e.appendU8(13),e.appendULeb(0),Hs(e,n,10),e.endBlock(),true;case 340:return vi(e,n,s,i,4),ai(e,a,0),e.callImport("copy_ptr"),true;case 324:case 320:case 319:case 333:l=4,c=40;break;case 315:l=1,c=44;break;case 316:l=1,c=45;break;case 330:case 329:l=1,c=40,p=58;break;case 317:l=2,c=46;break;case 318:l=2,c=47;break;case 332:case 331:l=2,c=40,p=59;break;case 322:case 335:l=4,c=42,p=56;break;case 321:case 334:l=8,c=41,p=55;break;case 323:case 336:l=8,c=43,p=57;break;case 325:{const t=Da(n,4);return e.local("pLocals"),e.i32_const(Da(n,1)),e.appendU8(106),vi(e,n,s,i,t),Zs(e,t),ei(Da(n,1),t),true}case 338:{const r=Da(n,5),o=Va(t,Da(n,4));return vi(e,n,s,i,r),ai(e,a,0),e.ptr_const(o),e.callImport("value_copy"),true}case 339:{const t=Da(n,5);return vi(e,n,s,i,t),ai(e,a,0),Zs(e,t),true}default:return  false}return o?(e.local("pLocals"),vi(e,n,s,i,l),e.appendU8(c),e.appendMemarg(0,0),si(e,a,p)):(vi(e,n,s,i,l),oi(e,a,c),e.appendU8(p),e.appendMemarg(0,0)),true}function Ti(e,t,n){const r=`${t}_${n.toString(16)}`;return "object"!=typeof e.importedFunctions[r]&&e.defineImportedFunction("s",r,t,false,n),r}function Ei(e,t,n,r,s,a){if(e.options.enableSimd&&ct$1.featureWasmSimd)switch(s){case 2:if(function(e,t,n){const r=o$1.mono_jiterp_get_simd_opcode(1,n),s=Oa[n];if(s)return Ii(e,t),e.appendSimd(s),si(e,Da(t,1),54),true;if(r>=0)return Ba.has(n)?(e.local("pLocals"),oi(e,Da(t,2),40),e.appendSimd(r,true),e.appendMemarg(0,0),xi(e,t)):(Ii(e,t),e.appendSimd(r),xi(e,t)),true;switch(n){case 6:case 7:case 8:case 9:{const r=Ca[n];return e.local("pLocals"),e.v128_const(0),oi(e,Da(t,2),r[0]),e.appendSimd(r[1]),e.appendU8(0),si(e,Da(t,1),253,11),true}case 14:return Ii(e,t,7),xi(e,t),true;case 15:return Ii(e,t,8),xi(e,t),true;case 16:return Ii(e,t,9),xi(e,t),true;case 17:return Ii(e,t,10),xi(e,t),true;default:return  false}}(e,t,a))return  true;break;case 3:if(function(e,t,n){const r=o$1.mono_jiterp_get_simd_opcode(2,n);if(r>=0){const o=$a.has(n),s=La[n];if(o)e.local("pLocals"),oi(e,Da(t,2),253,0),oi(e,Da(t,3),40),e.appendSimd(r),xi(e,t);else if(Array.isArray(s)){const n=Ja(e,Da(t,3)),o=s[0];if("number"!=typeof n)return He$1(`${e.functions[0].name}: Non-constant lane index passed to ExtractScalar`),false;if(n>=o||n<0)return He$1(`${e.functions[0].name}: ExtractScalar index ${n} out of range (0 - ${o-1})`),false;e.local("pLocals"),oi(e,Da(t,2),253,0),e.appendSimd(r),e.appendU8(n),si(e,Da(t,1),s[1]);}else Ai(e,t),e.appendSimd(r),xi(e,t);return  true}switch(n){case 191:return oi(e,Da(t,2),40),oi(e,Da(t,3),253,0),e.appendSimd(11),e.appendMemarg(0,0),true;case 10:case 11:return Ai(e,t),e.appendSimd(214),e.appendSimd(195),11===n&&e.appendU8(69),si(e,Da(t,1),54),true;case 12:case 13:{const r=13===n,o=r?71:65;return e.local("pLocals"),oi(e,Da(t,2),253,0),e.local("math_lhs128",34),oi(e,Da(t,3),253,0),e.local("math_rhs128",34),e.appendSimd(o),e.local("math_lhs128"),e.local("math_lhs128"),e.appendSimd(o),e.local("math_rhs128"),e.local("math_rhs128"),e.appendSimd(o),e.appendSimd(80),e.appendSimd(77),e.appendSimd(80),e.appendSimd(r?195:163),si(e,Da(t,1),54),true}case 47:{const n=Da(t,3),r=Ja(e,n);return e.local("pLocals"),oi(e,Da(t,2),253,0),"object"==typeof r?(e.appendSimd(12),e.appendBytes(r)):oi(e,n,253,0),e.appendSimd(14),xi(e,t),true}case 48:case 49:return function(e,t,n){const r=16/n,o=Da(t,3),s=Ja(e,o);if(2!==r&&4!==r&&mt(false,"Unsupported shuffle element size"),e.local("pLocals"),oi(e,Da(t,2),253,0),"object"==typeof s){const t=new Uint8Array(yc),o=2===r?new Uint16Array(s.buffer,s.byteOffset,n):new Uint32Array(s.buffer,s.byteOffset,n);for(let e=0,s=0;e<n;e++,s+=r){const n=o[e];for(let e=0;e<r;e++)t[s+e]=n*r+e;}e.appendSimd(12),e.appendBytes(t);}else {oi(e,o,253,0),4===n&&(e.v128_const(0),e.appendSimd(134)),e.v128_const(0),e.appendSimd(102),e.appendSimd(12);for(let t=0;t<n;t++)for(let n=0;n<r;n++)e.appendU8(t);ct$1.featureWasmRelaxedSimd?e.appendSimd(256):e.appendSimd(14),e.i32_const(4===n?2:1),e.appendSimd(107),e.appendSimd(12);for(let t=0;t<n;t++)for(let t=0;t<r;t++)e.appendU8(t);e.appendSimd(80);}return e.appendSimd(14),xi(e,t),true}(e,t,48===n?8:4);default:return  false}return  false}(e,t,a))return  true;break;case 4:if(function(e,t,n){const r=o$1.mono_jiterp_get_simd_opcode(3,n);if(r>=0){const o=Ra[n],s=Na[n];if(Array.isArray(o)){const n=o[0],s=Ja(e,Da(t,3));if("number"!=typeof s)return He$1(`${e.functions[0].name}: Non-constant lane index passed to ReplaceScalar`),false;if(s>=n||s<0)return He$1(`${e.functions[0].name}: ReplaceScalar index ${s} out of range (0 - ${n-1})`),false;e.local("pLocals"),oi(e,Da(t,2),253,0),oi(e,Da(t,4),o[1]),e.appendSimd(r),e.appendU8(s),xi(e,t);}else if(Array.isArray(s)){const n=s[0],o=Ja(e,Da(t,4));if("number"!=typeof o)return He$1(`${e.functions[0].name}: Non-constant lane index passed to store method`),false;if(o>=n||o<0)return He$1(`${e.functions[0].name}: Store lane ${o} out of range (0 - ${n-1})`),false;oi(e,Da(t,2),40),oi(e,Da(t,3),253,0),e.appendSimd(r),e.appendMemarg(0,0),e.appendU8(o);}else !function(e,t){e.local("pLocals"),oi(e,Da(t,2),253,0),oi(e,Da(t,3),253,0),oi(e,Da(t,4),253,0);}(e,t),e.appendSimd(r),xi(e,t);return  true}switch(n){case 0:return e.local("pLocals"),oi(e,Da(t,3),253,0),oi(e,Da(t,4),253,0),oi(e,Da(t,2),253,0),e.appendSimd(82),xi(e,t),true;case 7:{const n=Ja(e,Da(t,4));if("object"!=typeof n)return He$1(`${e.functions[0].name}: Non-constant indices passed to PackedSimd.Shuffle`),false;for(let t=0;t<32;t++){const r=n[t];if(r<0||r>31)return He$1(`${e.functions[0].name}: Shuffle lane index #${t} (${r}) out of range (0 - 31)`),false}return e.local("pLocals"),oi(e,Da(t,2),253,0),oi(e,Da(t,3),253,0),e.appendSimd(13),e.appendBytes(n),xi(e,t),true}default:return  false}}(e,t,a))return  true}switch(n){case 652:if(e.options.enableSimd&&ct$1.featureWasmSimd){e.local("pLocals");const n=K$1().slice(t+4,t+4+yc);e.v128_const(n),xi(e,t),qa.set(Da(t,1),{type:"v128",value:n});}else ai(e,Da(t,1),yc),e.ptr_const(t+4),Zs(e,yc);return  true;case 653:case 654:case 655:case 656:{const r=Ia[n],o=yc/r,s=Da(t,1),a=Da(t,2),i=Aa[n],c=ja[n];for(let t=0;t<o;t++)e.local("pLocals"),oi(e,a+t*wc,i),si(e,s+t*r,c);return  true}case 657:{zs[r]=(zs[r]||0)+1,ai(e,Da(t,1),yc),ai(e,Da(t,2),0);const n=Ti(e,"simd_p_p",o$1.mono_jiterp_get_simd_intrinsic(1,a));return e.callImport(n),true}case 658:{zs[r]=(zs[r]||0)+1,ai(e,Da(t,1),yc),ai(e,Da(t,2),0),ai(e,Da(t,3),0);const n=Ti(e,"simd_p_pp",o$1.mono_jiterp_get_simd_intrinsic(2,a));return e.callImport(n),true}case 659:{zs[r]=(zs[r]||0)+1,ai(e,Da(t,1),yc),ai(e,Da(t,2),0),ai(e,Da(t,3),0),ai(e,Da(t,4),0);const n=Ti(e,"simd_p_ppp",o$1.mono_jiterp_get_simd_intrinsic(3,a));return e.callImport(n),true}default:return Ve$1(`jiterpreter emit_simd failed for ${r}`),false}}function xi(e,t){si(e,Da(t,1),253,11);}function Ii(e,t,n){e.local("pLocals"),oi(e,Da(t,2),253,n||0);}function Ai(e,t){e.local("pLocals"),oi(e,Da(t,2),253,0),oi(e,Da(t,3),253,0);}function ji(e,t,n){if(559===n)return  true;if(!e.options.enableAtomics)return  false;const r=Ea[n];if(r){const n=r[2]>2;return e.local("pLocals"),pi(e,Da(t,2),t,true),oi(e,Da(t,3),n?41:40),e.appendAtomic(r[0],false),e.appendMemarg(0,r[2]),0!==r[1]&&e.appendU8(r[1]),si(e,Da(t,1),n?55:54),true}const o=xa[n];if(o){const n=o[2]>2;return e.local("pLocals"),pi(e,Da(t,2),t,true),oi(e,Da(t,4),n?41:40),oi(e,Da(t,3),n?41:40),e.appendAtomic(o[0],false),e.appendMemarg(0,o[2]),0!==o[1]&&e.appendU8(o[1]),si(e,Da(t,1),n?55:54),true}return  false}function $i(e,t,n){const r=Xa(t,271),o=function(e){271!==O$1(e)&&mt(false,"decodeSwitch called on a non-switch");const t=Pa(e,2),n=[];for(let r=0;r<t;r++){const t=e+8+4*r,o=t+2*P$1(t);n.push(o);}return n}(t);let s=false;if(o.length>e.options.maxSwitchSize)s=true;else for(const n of o)n>t&&e.branchTargets.add(n);if(s)return fa(14,o.length),Hs(e,t,27),true;const a=t+2*r;return e.branchTargets.add(a),e.block(),oi(e,Da(t,1),40),e.cfg.jumpTable(o,a),e.endBlock(),qs(e,t,n,28),true}const Li=64;let Ri,Bi,Ni,Oi=0;const Ci={};function Di(){return Bi||(Bi=[sa("interp_entry_prologue",na("mono_jiterp_interp_entry_prologue")),sa("interp_entry",na("mono_jiterp_interp_entry")),sa("unbox",na("mono_jiterp_object_unbox")),sa("stackval_from_data",na("mono_jiterp_stackval_from_data"))],Bi)}let Fi,Pi=class{constructor(e,t,n,r,o,s,a,i){this.imethod=e,this.method=t,this.argumentCount=n,this.unbox=o,this.hasThisReference=s,this.hasReturnValue=a,this.paramTypes=new Array(n);for(let e=0;e<n;e++)this.paramTypes[e]=P$1(r+4*e);this.defaultImplementation=i,this.result=0,this.hitCount=0;}generateName(){const e=o$1.mono_wasm_method_get_full_name(this.method);try{const t=Le$1(e);this.name=t;let n=t;if(n){const e=24;n.length>e&&(n=n.substring(n.length-e,n.length)),n=`${this.imethod.toString(16)}_${n}`;}else n=`${this.imethod.toString(16)}_${this.hasThisReference?"i":"s"}${this.hasReturnValue?"_r":""}_${this.argumentCount}`;this.traceName=n;}finally{e&&m$1(e);}}getTraceName(){return this.traceName||this.generateName(),this.traceName||"unknown"}getName(){return this.name||this.generateName(),this.name||"unknown"}};function Mi(){const e=[];let t=0;for(;0!=(t=o$1.mono_jiterp_tlqueue_next(1));){const n=Ci[t];n?e.push(n):Ve$1(`Failed to find corresponding info for method ptr ${t} from jit queue!`);}if(!e.length)return;let n=Ri;if(n?n.clear():(Ri=n=new Ds,n.defineType("unbox",{pMonoObject:127},127,true),n.defineType("interp_entry_prologue",{pData:127,this_arg:127},127,true),n.defineType("interp_entry",{pData:127,res:127},64,true),n.defineType("stackval_from_data",{type:127,result:127,value:127},64,true)),n.options.wasmBytesLimit<=da(6))return;const r=Vs();let s=0,a=true,i=false;try{n.appendU32(1836278016),n.appendU32(1);for(let t=0;t<e.length;t++){const r=e[t],o={};r.hasThisReference&&(o.this_arg=127),r.hasReturnValue&&(o.res=127);for(let e=0;e<r.argumentCount;e++)o[`arg${e}`]=127;o.rmethod=127,n.defineType(r.getTraceName(),o,64,!1);}n.generateTypeSection();const t=Di();n.compressImportNames=!0;for(let e=0;e<t.length;e++)t[e]||mt(!1,`trace #${e} missing`),n.defineImportedFunction("i",t[e][0],t[e][1],!0,t[e][2]);for(let e=0;e<t.length;e++)n.markImportAsUsed(t[e][0]);n._generateImportSection(!1),n.beginSection(3),n.appendULeb(e.length);for(let t=0;t<e.length;t++){const r=e[t].getTraceName();n.functionTypes[r]||mt(!1,"func type missing"),n.appendULeb(n.functionTypes[r][0]);}n.beginSection(7),n.appendULeb(e.length);for(let t=0;t<e.length;t++){const r=e[t].getTraceName();n.appendName(r),n.appendU8(0),n.appendULeb(n.importedFunctionCount+t);}n.beginSection(10),n.appendULeb(e.length);for(let t=0;t<e.length;t++){const r=e[t],o=r.getTraceName();n.beginFunction(o,{sp_args:127,need_unbox:127,scratchBuffer:127}),Vi(n,r),n.appendU8(11),n.endFunction(!0);}n.endSection(),s=Vs();const r=n.getArrayView();fa(6,r.length);const o=new WebAssembly.Module(r),i=n.getWasmImports(),c=new WebAssembly.Instance(o,i);for(let t=0;t<e.length;t++){const n=e[t],r=n.getTraceName(),o=c.exports[r];Ni.set(n.result,o),a=!1;}fa(2,e.length);}catch(e){i=true,a=false,He$1(`interp_entry code generation failed: ${e}`),Ks();}finally{const t=Vs();if(s?(fa(11,s-r),fa(12,t-s)):fa(11,t-r),i){Ve$1(`// ${e.length} trampolines generated, blob follows //`);let t="",r=0;try{n.inSection&&n.endSection();}catch(e){}const o=n.getArrayView(false,true);for(let e=0;e<o.length;e++){const n=o[e];n<16&&(t+="0"),t+=n.toString(16),t+=" ",t.length%10==0&&(Ve$1(`${r}\t${t}`),t="",r=e+1);}Ve$1(`${r}\t${t}`),Ve$1("// end blob //");}else a&&!i&&He$1("failed to generate trampoline for unknown reason");}}function zi(e,t,n,r,s){const a=o$1.mono_jiterp_type_get_raw_value_size(n),i=o$1.mono_jiterp_get_arg_offset(t,0,s);switch(a){case 256:e.local("sp_args"),e.local(r),e.appendU8(54),e.appendMemarg(i,2);break;case  -1:case  -2:case 1:case 2:case 4:switch(e.local("sp_args"),e.local(r),a){case  -1:e.appendU8(45),e.appendMemarg(0,0);break;case 1:e.appendU8(44),e.appendMemarg(0,0);break;case  -2:e.appendU8(47),e.appendMemarg(0,0);break;case 2:e.appendU8(46),e.appendMemarg(0,0);break;case 4:e.appendU8(40),e.appendMemarg(0,2);}e.appendU8(54),e.appendMemarg(i,2);break;default:e.ptr_const(n),e.local("sp_args"),e.i32_const(i),e.appendU8(106),e.local(r),e.callImport("stackval_from_data");}}function Vi(e,t){const n=_$1(Li);g$1(n,Li),T$1(n+ta(13),t.paramTypes.length+(t.hasThisReference?1:0)),t.hasThisReference&&(e.block(),e.local("rmethod"),e.i32_const(1),e.appendU8(113),e.appendU8(69),e.appendU8(13),e.appendULeb(0),e.local("this_arg"),e.callImport("unbox"),e.local("this_arg",33),e.endBlock()),e.ptr_const(n),e.local("scratchBuffer",34),e.local("rmethod"),e.i32_const(-2),e.appendU8(113),e.appendU8(54),e.appendMemarg(ta(6),0),e.local("scratchBuffer"),t.hasThisReference?e.local("this_arg"):e.i32_const(0),e.callImport("interp_entry_prologue"),e.local("sp_args",33),t.hasThisReference&&zi(e,t.imethod,0,"this_arg",0);for(let n=0;n<t.paramTypes.length;n++){const r=t.paramTypes[n];zi(e,t.imethod,r,`arg${n}`,n+(t.hasThisReference?1:0));}return e.local("scratchBuffer"),t.hasReturnValue?e.local("res"):e.i32_const(0),e.callImport("interp_entry"),e.appendU8(15),true}const Wi=16,Hi=0;let qi,Gi,Ji=0;const Xi=[],Qi={},Yi={};class Zi{constructor(e,t,n,r,s){this.queue=[],r||mt(false,"Expected nonzero arg_offsets pointer"),this.method=e,this.rmethod=t,this.catchExceptions=s,this.cinfo=n,this.addr=P$1(n+0),this.wrapper=P$1(n+8),this.signature=P$1(n+12),this.noWrapper=0!==N$1(n+28),this.hasReturnValue=-1!==F$1(n+24),this.returnType=o$1.mono_jiterp_get_signature_return_type(this.signature),this.paramCount=o$1.mono_jiterp_get_signature_param_count(this.signature),this.hasThisReference=0!==o$1.mono_jiterp_get_signature_has_this(this.signature);const a=o$1.mono_jiterp_get_signature_params(this.signature);this.paramTypes=new Array(this.paramCount);for(let e=0;e<this.paramCount;e++)this.paramTypes[e]=P$1(a+4*e);const i=this.paramCount+(this.hasThisReference?1:0);this.argOffsets=new Array(this.paramCount);for(let e=0;e<i;e++)this.argOffsets[e]=P$1(r+4*e);this.target=this.noWrapper?this.addr:this.wrapper,this.result=0,this.wasmNativeReturnType=this.returnType&&this.hasReturnValue?tc[o$1.mono_jiterp_type_to_stind(this.returnType)]:64,this.wasmNativeSignature=this.paramTypes.map((e=>tc[o$1.mono_jiterp_type_to_ldind(e)])),this.enableDirect=_a().directJitCalls&&!this.noWrapper&&this.wasmNativeReturnType&&(0===this.wasmNativeSignature.length||this.wasmNativeSignature.every((e=>e))),this.enableDirect&&(this.target=this.addr);let c=this.target.toString(16);const l=Ji++;this.name=`${this.enableDirect?"jcp":"jcw"}_${c}_${l.toString(16)}`;}}function Ki(e){let t=Xi[e];return t||(e>=Xi.length&&(Xi.length=e+1),Gi||(Gi=Gs()),Xi[e]=t=Gi.get(e)),t}function ec(){const e=[];let t=0;for(;0!=(t=o$1.mono_jiterp_tlqueue_next(0));){const n=Yi[t];if(n)for(let t=0;t<n.length;t++)0===n[t].result&&e.push(n[t]);else Ve$1(`Failed to find corresponding info list for method ptr ${t} from jit queue!`);}if(!e.length)return;let n=qi;if(n?n.clear():(qi=n=new Ds,n.defineType("trampoline",{ret_sp:127,sp:127,ftndesc:127,thrown:127},64,true),n.defineType("begin_catch",{ptr:127},64,true),n.defineType("end_catch",{},64,true),n.defineImportedFunction("i","begin_catch","begin_catch",true,na("mono_jiterp_begin_catch")),n.defineImportedFunction("i","end_catch","end_catch",true,na("mono_jiterp_end_catch"))),n.options.wasmBytesLimit<=da(6))return void o$1.mono_jiterp_tlqueue_clear(0);n.options.enableWasmEh&&(ct$1.featureWasmEh||(ua({enableWasmEh:false}),n.options.enableWasmEh=false));const r=Vs();let s=0,a=true,i=false;const c=[];try{Gi||(Gi=Gs()),n.appendU32(1836278016),n.appendU32(1);for(let t=0;t<e.length;t++){const r=e[t],o={};if(r.enableDirect){r.hasThisReference&&(o.this=127);for(let e=0;e<r.wasmNativeSignature.length;e++)o[`arg${e}`]=r.wasmNativeSignature[e];o.rgctx=127;}else {const e=(r.hasThisReference?1:0)+(r.hasReturnValue?1:0)+r.paramCount;for(let t=0;t<e;t++)o[`arg${t}`]=127;o.ftndesc=127;}n.defineType(r.name,o,r.enableDirect?r.wasmNativeReturnType:64,!1);const s=Ki(r.target);"function"!=typeof s&&mt(!1,`expected call target to be function but was ${s}`),c.push([r.name,r.name,s]);}n.generateTypeSection(),n.compressImportNames=!0;for(let e=0;e<c.length;e++)n.defineImportedFunction("i",c[e][0],c[e][1],!1,c[e][2]);for(let e=0;e<c.length;e++)n.markImportAsUsed(c[e][0]);n.markImportAsUsed("begin_catch"),n.markImportAsUsed("end_catch"),n._generateImportSection(!1),n.beginSection(3),n.appendULeb(e.length),n.functionTypes.trampoline||mt(!1,"func type missing");for(let t=0;t<e.length;t++)n.appendULeb(n.functionTypes.trampoline[0]);n.beginSection(7),n.appendULeb(e.length);for(let t=0;t<e.length;t++){const r=e[t];n.appendName(r.name),n.appendU8(0),n.appendULeb(n.importedFunctionCount+t);}n.beginSection(10),n.appendULeb(e.length);for(let t=0;t<e.length;t++){const r=e[t];if(n.beginFunction("trampoline",{old_sp:127}),!sc(n,r))throw new Error(`Failed to generate ${r.name}`);n.appendU8(11),n.endFunction(!0);}n.endSection(),s=Vs();const t=n.getArrayView();fa(6,t.length);const r=new WebAssembly.Module(t),i=n.getWasmImports(),l=new WebAssembly.Instance(r,i);for(let t=0;t<e.length;t++){const n=e[t],r=Js(1,l.exports[n.name]);if(n.result=r,r>0){o$1.mono_jiterp_register_jit_call_thunk(n.cinfo,r);for(let e=0;e<n.queue.length;e++)o$1.mono_jiterp_register_jit_call_thunk(n.queue[e],r);n.enableDirect&&fa(4,1),fa(3,1);}n.queue.length=0,a=!1;}}catch(e){i=true,a=false,He$1(`jit_call code generation failed: ${e}`),Ks();}finally{const t=Vs();if(s?(fa(11,s-r),fa(12,t-s)):fa(11,t-r),i||a)for(let t=0;t<e.length;t++)e[t].result=-1;if(i){Ve$1(`// ${e.length} jit call wrappers generated, blob follows //`);for(let t=0;t<e.length;t++)Ve$1(`// #${t} === ${e[t].name} hasThis=${e[t].hasThisReference} hasRet=${e[t].hasReturnValue} wasmArgTypes=${e[t].wasmNativeSignature}`);let t="",r=0;try{n.inSection&&n.endSection();}catch(e){}const o=n.getArrayView(false,true);for(let e=0;e<o.length;e++){const n=o[e];n<16&&(t+="0"),t+=n.toString(16),t+=" ",t.length%10==0&&(Ve$1(`${r}\t${t}`),t="",r=e+1);}Ve$1(`${r}\t${t}`),Ve$1("// end blob //");}else a&&!i&&He$1("failed to generate trampoline for unknown reason");}}const tc={65535:127,70:127,71:127,72:127,73:127,74:127,75:127,76:126,77:127,78:125,79:124,80:127,81:127,82:127,83:127,84:127,85:126,86:125,87:124,223:127},nc={70:44,71:45,72:46,73:47,74:40,75:40,76:41,77:40,78:42,79:43,80:40,81:54,82:58,83:59,84:54,85:55,86:56,87:57,223:54};function rc(e,t,n){e.local("sp"),e.appendU8(n),e.appendMemarg(t,0);}function oc(e,t){e.local("sp"),e.i32_const(t),e.appendU8(106);}function sc(e,t){let n=0;e.options.enableWasmEh&&e.block(64,6),t.hasReturnValue&&t.enableDirect&&e.local("ret_sp"),t.hasThisReference&&(rc(e,t.argOffsets[0],40),n++),t.hasReturnValue&&!t.enableDirect&&e.local("ret_sp");for(let r=0;r<t.paramCount;r++){const s=t.argOffsets[n+r];if(N$1(P$1(t.cinfo+Wi)+r)==Hi)rc(e,s,40);else if(t.enableDirect){const n=o$1.mono_jiterp_type_to_ldind(t.paramTypes[r]);if(n||mt(false,`No load opcode for ${t.paramTypes[r]}`),65535===n)oc(e,s);else {const o=nc[n];if(!o)return He$1(`No wasm load op for arg #${r} type ${t.paramTypes[r]} cil opcode ${n}`),false;rc(e,s,o);}}else oc(e,s);}if(e.local("ftndesc"),(t.enableDirect||t.noWrapper)&&(e.appendU8(40),e.appendMemarg(4,0)),e.callImport(t.name),t.hasReturnValue&&t.enableDirect){const n=o$1.mono_jiterp_type_to_stind(t.returnType),r=nc[n];if(!r)return He$1(`No wasm store op for return type ${t.returnType} cil opcode ${n}`),false;e.appendU8(r),e.appendMemarg(0,0);}return e.options.enableWasmEh&&(e.appendU8(7),e.appendULeb(e.getTypeIndex("__cpp_exception")),e.callImport("begin_catch"),e.callImport("end_catch"),e.local("thrown"),e.i32_const(1),e.appendU8(54),e.appendMemarg(0,2),e.endBlock()),e.appendU8(15),true}const ac=30;let ic,cc,lc=false;const pc=[],uc=[];class dc{constructor(e){this.name=e,this.eip=0;}}class fc{constructor(e,t,n){this.ip=e>>>0,this.index=t,this.isVerbose=!!n;}get hitCount(){return o$1.mono_jiterp_get_trace_hit_count(this.index)}}const _c={};let mc=1;const hc={},gc={},bc=4,yc=16,wc=8;let kc,Sc;const vc=["asin","acos","atan","asinh","acosh","atanh","cos","sin","tan","cosh","sinh","tanh","exp","log","log2","log10","cbrt"],Uc=["fmod","atan2","pow"],Tc=["asinf","acosf","atanf","asinhf","acoshf","atanhf","cosf","sinf","tanf","coshf","sinhf","tanhf","expf","logf","log2f","log10f","cbrtf"],Ec=["fmodf","atan2f","powf"];function xc(e,t,n){if(o$1.mono_jiterp_trace_bailout(n),14===n)return e;const r=gc[t];if(!r)return void He$1(`trace info not found for ${t}`);let s=r.bailoutCounts;s||(r.bailoutCounts=s={});const a=s[n];return s[n]=a?a+1:1,r.bailoutCount?r.bailoutCount++:r.bailoutCount=1,e}function Ic(){if(Sc)return Sc;Sc=[sa("bailout",xc),sa("copy_ptr",na("mono_wasm_copy_managed_pointer")),sa("entry",na("mono_jiterp_increase_entry_count")),sa("value_copy",na("mono_jiterp_value_copy")),sa("gettype",na("mono_jiterp_gettype_ref")),sa("castv2",na("mono_jiterp_cast_v2")),sa("hasparent",na("mono_jiterp_has_parent_fast")),sa("imp_iface",na("mono_jiterp_implements_interface")),sa("imp_iface_s",na("mono_jiterp_implements_special_interface")),sa("box",na("mono_jiterp_box_ref")),sa("localloc",na("mono_jiterp_localloc")),["ckovr_i4","overflow_check_i4",na("mono_jiterp_overflow_check_i4")],["ckovr_u4","overflow_check_i4",na("mono_jiterp_overflow_check_u4")],sa("newobj_i",na("mono_jiterp_try_newobj_inlined")),sa("newstr",na("mono_jiterp_try_newstr")),sa("newarr",na("mono_jiterp_try_newarr")),sa("ld_del_ptr",na("mono_jiterp_ld_delegate_method_ptr")),sa("ldtsflda",na("mono_jiterp_ldtsflda")),sa("conv",na("mono_jiterp_conv")),sa("relop_fp",na("mono_jiterp_relop_fp")),sa("safepoint",na("mono_jiterp_do_safepoint")),sa("hashcode",na("mono_jiterp_get_hashcode")),sa("try_hash",na("mono_jiterp_try_get_hashcode")),sa("hascsize",na("mono_jiterp_object_has_component_size")),sa("hasflag",na("mono_jiterp_enum_hasflag")),sa("array_rank",na("mono_jiterp_get_array_rank")),["a_elesize","array_rank",na("mono_jiterp_get_array_element_size")],sa("stfld_o",na("mono_jiterp_set_object_field")),["stelemr_tc","stelemr",na("mono_jiterp_stelem_ref")],sa("fma",na("fma")),sa("fmaf",na("fmaf"))],uc.length>0&&(Sc.push(["trace_eip","trace_eip",Ac]),Sc.push(["trace_args","trace_eip",jc])),(ct$1.emscriptenBuildOptions.enableEventPipe||ct$1.emscriptenBuildOptions.enableDevToolsProfiler)&&(Sc.push(sa("prof_enter",na("mono_jiterp_prof_enter"))),Sc.push(sa("prof_samplepoint",na("mono_jiterp_prof_samplepoint"))),Sc.push(sa("prof_leave",na("mono_jiterp_prof_leave"))));const e=(e,t)=>{for(let n=0;n<e.length;n++){const r=e[n];Sc.push([r,t,na(r)]);}};return e(Tc,"mathop_f_f"),e(Ec,"mathop_ff_f"),e(vc,"mathop_d_d"),e(Uc,"mathop_dd_d"),Sc}function Ac(e,t){const n=_c[e];if(!n)throw new Error(`Unrecognized instrumented trace id ${e}`);n.eip=t,ic=n;}function jc(e,t){if(!ic)throw new Error("No trace active");ic.operand1=e>>>0,ic.operand2=t>>>0;}function $c(e,t,n,r){if("number"==typeof r)o$1.mono_jiterp_adjust_abort_count(r,1),r=Ls(r);else {let e=hc[r];"number"!=typeof e?e=1:e++,hc[r]=e;}gc[e].abortReason=r;}function Lc(e){if(!ct$1.runtimeReady)return;if(cc||(cc=_a()),!cc.enableStats)return;const t=da(9),n=da(10),r=da(7),s=da(8),a=da(3),i=da(4),c=da(2),l=da(1),p=da(0),u=da(6),d=da(11),f=da(12),_=da(13),m=da(14),h=t/(t+n)*100,g=o$1.mono_jiterp_get_rejected_trace_count(),b=cc.eliminateNullChecks?r.toString():"off",y=cc.zeroPageOptimization?s.toString()+(ia()?"":" (disabled)"):"off",w=cc.enableBackwardBranches?`emitted: ${t}, failed: ${n} (${h.toFixed(1)}%)`:": off",k=a?cc.directJitCalls?`direct jit calls: ${i} (${(i/a*100).toFixed(1)}%)`:"direct jit calls: off":"";if(Ve$1(`// jitted ${u}b; ${l} traces (${(l/p*100).toFixed(1)}%) (${g} rejected); ${a} jit_calls; ${c} interp_entries`),Ve$1(`// cknulls pruned: ${b}, fused: ${y}; back-brs ${w}; switch tgts ${_}/${m+_}; ${k}`),Ve$1(`// time: ${0|d}ms generating, ${0|f}ms compiling wasm.`),!e){if(cc.countBailouts){const e=Object.values(gc);e.sort(((e,t)=>(t.bailoutCount||0)-(e.bailoutCount||0)));for(let e=0;e<ga.length;e++){const t=o$1.mono_jiterp_get_trace_bailout_count(e);t&&Ve$1(`// traces bailed out ${t} time(s) due to ${ga[e]}`);}for(let t=0,n=0;t<e.length&&n<ac;t++){const r=e[t];if(r.bailoutCount){n++,Ve$1(`${r.name}: ${r.bailoutCount} bailout(s)`);for(const e in r.bailoutCounts)Ve$1(`  ${ga[e]} x${r.bailoutCounts[e]}`);}}}if(cc.estimateHeat){const e={},t=Object.values(gc);for(let n=0;n<t.length;n++){const r=t[n];r.abortReason&&"end-of-body"!==r.abortReason&&(e[r.abortReason]?e[r.abortReason]+=r.hitCount:e[r.abortReason]=r.hitCount);}t.sort(((e,t)=>t.hitCount-e.hitCount)),Ve$1("// hottest failed traces:");for(let e=0,n=0;e<t.length&&n<ac;e++)if(t[e].name&&!(t[e].fnPtr||t[e].name.indexOf("Xunit.")>=0)){if(t[e].abortReason){if(t[e].abortReason.startsWith("mono_icall_")||t[e].abortReason.startsWith("ret."))continue;switch(t[e].abortReason){case "trace-too-small":case "trace-too-big":case "call":case "callvirt.fast":case "calli.nat.fast":case "calli.nat":case "call.delegate":case "newobj":case "newobj_vt":case "newobj_slow":case "switch":case "rethrow":case "end-of-body":case "ret":case "intrins_marvin_block":case "intrins_ascii_chars_to_uppercase":continue}}n++,Ve$1(`${t[e].name} @${t[e].ip} (${t[e].hitCount} hits) ${t[e].abortReason}`);}const n=[];for(const t in e)n.push([t,e[t]]);n.sort(((e,t)=>t[1]-e[1])),Ve$1("// heat:");for(let e=0;e<n.length;e++)Ve$1(`// ${n[e][0]}: ${n[e][1]}`);}else {for(let e=0;e<691;e++){const t=Ls(e),n=o$1.mono_jiterp_adjust_abort_count(e,0);n>0?hc[t]=n:delete hc[t];}const e=Object.keys(hc);e.sort(((e,t)=>hc[t]-hc[e]));for(let t=0;t<e.length;t++)Ve$1(`// ${e[t]}: ${hc[e[t]]} abort(s)`);}for(const e in zs)Ve$1(`// simd ${e}: ${zs[e]} fallback insn(s)`);}}const Rc="https://dotnet.generated.invalid/interp_pgo";async function Bc(){if(!lt$1.is_runtime_running())return void Ve$1("Skipped saving interp_pgo table (already exited)");const e=await Cc(Rc);if(e)try{const t=o$1.mono_interp_pgo_save_table(0,0);if(t<=0)return void Ve$1("Failed to save interp_pgo table (No data to save)");const r=_$1(t);if(0!==o$1.mono_interp_pgo_save_table(r,t))return void He$1("Failed to save interp_pgo table (Unknown error)");const s=K$1().slice(r,r+t);await async function(e,t,r){try{const r=await Oc();if(!r)return !1;const o=n$1?new Uint8Array(t).slice(0):t,s=new Response(o,{headers:{"content-type":"application/octet-stream","content-length":t.byteLength.toString()}});return await r.put(e,s),!0}catch(t){return We$1("Failed to store entry to the cache: "+e,t),!1}}(e,s)&&Ve$1("Saved interp_pgo table to cache"),async function(e,t){try{const n=await Oc();if(!n)return;const r=await n.keys();for(const o of r)o.url&&o.url!==t&&o.url.startsWith(e)&&await n.delete(o);}catch(e){return}}(Rc,e),m$1(r);}catch(e){He$1(`Failed to save interp_pgo table: ${e}`);}else He$1("Failed to save interp_pgo table (No cache key)");}async function Nc(){const e=await Cc(Rc);if(!e)return void He$1("Failed to create cache key for interp_pgo table");const t=await async function(e){try{const t=await Oc();if(!t)return;const n=await t.match(e);if(!n)return;return n.arrayBuffer()}catch(t){return void We$1("Failed to load entry from the cache: "+e,t)}}(e);if(!t)return void Ve$1("Failed to load interp_pgo table (No table found in cache)");const n=_$1(t.byteLength);K$1().set(new Uint8Array(t),n),o$1.mono_interp_pgo_load_table(n,t.byteLength)&&He$1("Failed to load interp_pgo table (Unknown error)"),m$1(n);}async function Oc(){if(st$1&&false===globalThis.window.isSecureContext)return We$1("Failed to open the cache, running on an insecure origin"),null;if(void 0===globalThis.caches)return We$1("Failed to open the cache, probably running on an insecure origin"),null;const e=`dotnet-resources${document.baseURI.substring(document.location.origin.length)}`;try{return await globalThis.caches.open(e)||null}catch(e){return We$1("Failed to open cache"),null}}async function Cc(t){if(!ct$1.subtle)return null;const n=Object.assign({},ct$1.config);n.resourcesHash=n.resources.hash,delete n.assets,delete n.resources,n.preferredIcuAsset=lt$1.preferredIcuAsset,delete n.forwardConsoleLogsToWS,delete n.diagnosticTracing,delete n.appendElementOnExit,delete n.interopCleanupOnExit,delete n.dumpThreadsOnNonZeroExit,delete n.logExitCode,delete n.pthreadPoolInitialSize,delete n.pthreadPoolUnusedSize,delete n.asyncFlushOnExit,delete n.remoteSources,delete n.ignorePdbLoadErrors,delete n.maxParallelDownloads,delete n.enableDownloadRetry,delete n.extensions,delete n.runtimeId,delete n.jsThreadBlockingMode,n.GitHash=lt$1.gitHash,n.ProductVersion=e$1;const r=JSON.stringify(n),o=await ct$1.subtle.digest("SHA-256",(new TextEncoder).encode(r)),s=new Uint8Array(o);return `${t}-${Array.from(s).map((e=>e.toString(16).padStart(2,"0"))).join("")}`}async function Dc(e){const t=lt$1.config.resources.lazyAssembly;if(!t)throw new Error("No assemblies have been marked as lazy-loadable. Use the 'BlazorWebAssemblyLazyLoad' item group in your project file to enable lazy loading an assembly.");let n=e;e.endsWith(".dll")?n=e.substring(0,e.length-4):e.endsWith(".wasm")&&(n=e.substring(0,e.length-5));const r=n+".dll",o=n+".wasm";let s=null;for(let e=0;e<t.length;e++){const n=t[e];if(n.virtualPath===r||n.virtualPath===o){s=n,s.behavior="assembly";break}}if(null==s)throw new Error(`${e} must be marked with 'BlazorWebAssemblyLazyLoad' item group in your project file to allow lazy-loading.`);if(lt$1.loadedAssemblies.includes(s.name))return  false;const a=n+".pdb";let i=false,c=null;if(0!=lt$1.config.debugLevel&&lt$1.isDebuggingSupported())for(let e=0;e<t.length;e++)if(t[e].virtualPath===a){i=true,c=t[e],c.behavior="pdb";break}const l=lt$1.retrieve_asset_download(s);let p=null,u=null;if(i){const e=null!=c?lt$1.retrieve_asset_download(c):Promise.resolve(null),[t,n]=await Promise.all([l,e]);p=new Uint8Array(t),u=n?new Uint8Array(n):null;}else {const e=await l;p=new Uint8Array(e),u=null;}return function(e,t){lt$1.assert_runtime_running();const n=Ke$1.stackSave();try{const n=Ln(4),r=Rn(n,2),o=Rn(n,3);Hn(r,21),Hn(o,21),Uo(r,e,4),Uo(o,t,4),Sn(wn.LoadLazyAssembly,n);}finally{lt$1.is_runtime_running()&&Ke$1.stackRestore(n);}}(p,u),true}async function Fc(e){const t=lt$1.config.resources.satelliteResources;t&&await Promise.all(e.filter((e=>Object.prototype.hasOwnProperty.call(t,e))).map((e=>{const n=[];for(let r=0;r<t[e].length;r++){const o=t[e][r];o.behavior="resource",o.culture=e,n.push(lt$1.retrieve_asset_download(o));}return n})).reduce(((e,t)=>e.concat(t)),new Array).map((async e=>{const t=await e;!function(e){lt$1.assert_runtime_running();const t=Ke$1.stackSave();try{const t=Ln(3),n=Rn(t,2);Hn(n,21),Uo(n,e,4),Sn(wn.LoadSatelliteAssembly,t);}finally{lt$1.is_runtime_running()&&Ke$1.stackRestore(t);}}(new Uint8Array(t));})));}function Pc(e){if(e===l$1)return null;const t=o$1.mono_wasm_read_as_bool_or_null_unsafe(e);return 0!==t&&(1===t||null)}function Mc(e){if(e)try{(e=e.toLocaleLowerCase().replace("_","-")).startsWith("zh-")&&(e=e.replace("-chs","-Hans").replace("-cht","-Hant"));const t=Intl.getCanonicalLocales(e);return t.length>0?t[0]:void 0}catch(e){return}}const zc=[function(e){Qo&&(globalThis.clearTimeout(Qo),Qo=void 0),Qo=Ke$1.safeSetTimeout(mono_wasm_schedule_timer_tick,e);},function(e,t,n,r,o){if(true!==ct$1.mono_wasm_runtime_is_ready)return;const s=K$1(),a=0!==e?Le$1(e).concat(".dll"):"",i=ht(new Uint8Array(s.buffer,oe$1(t,0),n));let c;r&&(c=ht(new Uint8Array(s.buffer,oe$1(r,0),o))),Lt({eventName:"AssemblyLoaded",assembly_name:a,assembly_b64:i,pdb_b64:c});},function(e,t){const n=Le$1(t);et$1.logging&&"function"==typeof et$1.logging.debugger&&et$1.logging.debugger(e,n);},function(e,t,n,r){const o={res_ok:e,res:{id:t,value:ht(new Uint8Array(K$1().buffer,oe$1(n,0),r))}};bt.has(t)&&We$1(`Adding an id (${t}) that already exists in commands_received`),bt.set(t,o);},function mono_wasm_fire_debugger_agent_message_with_data(e,t){mono_wasm_fire_debugger_agent_message_with_data_to_pause(ht(new Uint8Array(K$1().buffer,oe$1(e,0),t)));},mono_wasm_fire_debugger_agent_message_with_data_to_pause,function(){Xo||(Xo=Ke$1.safeSetTimeout(es,0));},function(e,t,n,r,s,a,i,c){if(n||mt(false,"expected instruction pointer"),n>>>=0,e>>>=0,t>>>=0,s>>>=0,cc||(cc=_a()),!cc.enableTraces)return 1;if(cc.wasmBytesLimit<=da(6))return 1;if(lc)return 1;let l,p=gc[r];if(p||(gc[r]=p=new fc(n,r,i)),fa(0,1),cc.estimateHeat||uc.length>0||p.isVerbose){const e=o$1.mono_wasm_method_get_full_name(t);l=Le$1(e),m$1(e);}const u=Le$1(o$1.mono_wasm_method_get_name(t));p.name=l||u;let d=cc.noExitBackwardBranches?function(e,t,n){const r=t+n,o=[],s=(e-t)/2;for(;e<r;){const n=(e-t)/2,r=O$1(e),a=Xa(e,r);if(271===r);else {const t=bi(e,r);if("number"!=typeof t){e+=2*a;continue}if(0===t){Ve$1(`opcode @${e} branch target is self. aborting backbranch table generation`);break}if(t<0){const r=n+t;if(r<0){Ve$1(`opcode @${e}'s displacement of ${t} goes before body: ${r}. aborting backbranch table generation`);break}r>=s&&o.push(r);}switch(r){case 132:case 133:o.push(n+a);}}e+=2*a;}return o.length<=0?null:new Uint16Array(o)}(n,s,a):null;if(d&&n!==s){const e=(n-s)/2;let t=false;for(let n=0;n<d.length;n++)if(d[n]>=e){t=true;break}t||(d=null);}const f=function(e,t,n,r,s,a,i,c,l){let p=kc;p?p.clear():(kc=p=new Ds,function(e){e.defineType("trace",{frame:127,pLocals:127,cinfo:127,ip:127},127,true),e.defineType("bailout",{retval:127,base:127,reason:127},127,true),e.defineType("copy_ptr",{dest:127,src:127},64,true),e.defineType("value_copy",{dest:127,src:127,klass:127},64,true),e.defineType("entry",{imethod:127},127,true),e.defineType("strlen",{ppString:127,pResult:127},127,true),e.defineType("getchr",{ppString:127,pIndex:127,pResult:127},127,true),e.defineType("getspan",{destination:127,span:127,index:127,element_size:127},127,true),e.defineType("overflow_check_i4",{lhs:127,rhs:127,opcode:127},127,true),e.defineType("mathop_d_d",{value:124},124,true),e.defineType("mathop_dd_d",{lhs:124,rhs:124},124,true),e.defineType("mathop_f_f",{value:125},125,true),e.defineType("mathop_ff_f",{lhs:125,rhs:125},125,true),e.defineType("fmaf",{x:125,y:125,z:125},125,true),e.defineType("fma",{x:124,y:124,z:124},124,true),e.defineType("trace_eip",{traceId:127,eip:127},64,true),e.defineType("newobj_i",{ppDestination:127,vtable:127},127,true),e.defineType("newstr",{ppDestination:127,length:127},127,true),e.defineType("newarr",{ppDestination:127,vtable:127,length:127},127,true),e.defineType("localloc",{destination:127,len:127,frame:127},64,true),e.defineType("ld_del_ptr",{ppDestination:127,ppSource:127},64,true),e.defineType("ldtsflda",{ppDestination:127,offset:127},64,true),e.defineType("gettype",{destination:127,source:127},127,true),e.defineType("castv2",{destination:127,source:127,klass:127,opcode:127},127,true),e.defineType("hasparent",{klass:127,parent:127},127,true),e.defineType("imp_iface",{vtable:127,klass:127},127,true),e.defineType("imp_iface_s",{obj:127,vtable:127,klass:127},127,true),e.defineType("box",{vtable:127,destination:127,source:127,vt:127},64,true),e.defineType("conv",{destination:127,source:127,opcode:127},127,true),e.defineType("relop_fp",{lhs:124,rhs:124,opcode:127},127,true),e.defineType("safepoint",{frame:127,ip:127},64,true),e.defineType("prof_enter",{frame:127,ip:127},64,true),e.defineType("prof_samplepoint",{frame:127,ip:127},64,true),e.defineType("prof_leave",{frame:127,ip:127},64,true),e.defineType("hashcode",{ppObj:127},127,true),e.defineType("try_hash",{ppObj:127},127,true),e.defineType("hascsize",{ppObj:127},127,true),e.defineType("hasflag",{klass:127,dest:127,sp1:127,sp2:127},64,true),e.defineType("array_rank",{destination:127,source:127},127,true),e.defineType("stfld_o",{locals:127,fieldOffsetBytes:127,targetLocalOffsetBytes:127,sourceLocalOffsetBytes:127},127,true),e.defineType("notnull",{ptr:127,expected:127,traceIp:127,ip:127},64,true),e.defineType("stelemr",{o:127,aindex:127,ref:127},127,true),e.defineType("simd_p_p",{arg0:127,arg1:127},64,true),e.defineType("simd_p_pp",{arg0:127,arg1:127,arg2:127},64,true),e.defineType("simd_p_ppp",{arg0:127,arg1:127,arg2:127,arg3:127},64,true);const t=Ic();for(let n=0;n<t.length;n++)t[n]||mt(false,`trace #${n} missing`),e.defineImportedFunction("i",t[n][0],t[n][1],true,t[n][2]);}(p)),cc=p.options;const u=r+s,d=`${t}:${(n-r).toString(16)}`,f=Vs();let _=0,m=true,h=false;const g=gc[a],b=g.isVerbose||i&&uc.findIndex((e=>i.indexOf(e)>=0))>=0;b&&!i&&mt(false,"Expected methodFullName if trace is instrumented");const y=b?mc++:0;b&&(Ve$1(`instrumenting: ${i}`),_c[y]=new dc(i)),p.compressImportNames=!b;try{p.appendU32(1836278016),p.appendU32(1),p.generateTypeSection();const t={disp:127,cknull_ptr:127,dest_ptr:127,src_ptr:127,memop_dest:127,memop_src:127,index:127,count:127,math_lhs32:127,math_rhs32:127,math_lhs64:126,math_rhs64:126,temp_f32:125,temp_f64:124};p.options.enableSimd&&(t.v128_zero=123,t.math_lhs128=123,t.math_rhs128=123);let s=!0,i=0;if(p.defineFunction({type:"trace",name:d,export:!0,locals:t},(()=>{switch(p.base=n,p.traceIndex=a,p.frame=e,O$1(n)){case 674:case 675:case 677:case 676:break;default:throw new Error(`Expected *ip to be a jiterpreter opcode but it was ${O$1(n)}`)}return p.cfg.initialize(r,c,b?1:0),i=function(e,t,n,r,s,a,i,c){let l=!0,p=!1,u=!1,d=!1,f=0,_=0,m=0;Za(),a.backBranchTraceLevel=i?2:0;let h=a.cfg.entry(n);for(;n&&n;){if(a.cfg.ip=n,n>=s){$c(a.traceIndex,0,0,"end-of-body"),i&&Ve$1(`instrumented trace ${t} exited at end of body @${n.toString(16)}`);break}const g=a.options.maxModuleSize-300-a.bytesGeneratedSoFar-a.cfg.overheadBytes;if(a.size>=g){$c(a.traceIndex,0,0,"trace-too-big"),i&&Ve$1(`instrumented trace ${t} exited because of size limit at @${n.toString(16)} (spaceLeft=${g}b)`);break}let b=O$1(n);const y=o$1.mono_jiterp_get_opcode_info(b,2),w=o$1.mono_jiterp_get_opcode_info(b,3),k=Xa(n,b),S=b>=657&&b<=659,v=S?b-657+2:0,U=S?Da(n,1+v):0;b>=0&&b<691||mt(!1,`invalid opcode ${b}`);const T=S?ba[v][U]:Ls(b),E=n,x=a.options.noExitBackwardBranches&&Ha(n,r,c),I=a.branchTargets.has(n),A=x||I||l&&c,j=m+_+a.branchTargets.size;let $=!1,L=oa(b);switch(x&&(a.backBranchTraceLevel>1&&Ve$1(`${t} recording back branch target 0x${n.toString(16)}`),a.backBranchOffsets.push(n)),A&&(u=!1,d=!1,ti(a,n,x),p=!0,Za(),m=0),L<-1&&p&&(L=-2===L?2:0),l=!1,271===b||(pc.indexOf(b)>=0?(Hs(a,n,23),b=678):u&&(b=678)),b){case 271:$i(a,n,j)||(n=0);break;case 678:u&&(d||a.appendU8(0),d=!0);break;case 313:case 314:ii(a,Da(n,1),0,Da(n,2));break;case 312:ai(a,Da(n,1),0),oi(a,Da(n,2),40),a.local("frame"),a.callImport("localloc");break;case 285:oi(a,Da(n,1),40),a.i32_const(0),oi(a,Da(n,2),40),a.appendU8(252),a.appendU8(11),a.appendU8(0);break;case 286:oi(a,Da(n,1),40),Qs(a,0,Da(n,2));break;case 310:{const e=Da(n,3),t=Da(n,2),r=Da(n,1),o=Ja(a,e);0!==o&&("number"!=typeof o?(oi(a,e,40),a.local("count",34),a.block(64,4)):(a.i32_const(o),a.local("count",33)),oi(a,r,40),a.local("dest_ptr",34),a.appendU8(69),oi(a,t,40),a.local("src_ptr",34),a.appendU8(69),a.appendU8(114),a.block(64,4),Hs(a,n,2),a.endBlock(),"number"==typeof o&&Ys(a,0,0,o,!1,"dest_ptr","src_ptr")||(a.local("dest_ptr"),a.local("src_ptr"),a.local("count"),a.appendU8(252),a.appendU8(10),a.appendU8(0),a.appendU8(0)),"number"!=typeof o&&a.endBlock());break}case 311:{const e=Da(n,3),t=Da(n,2);pi(a,Da(n,1),n,!0),oi(a,t,40),oi(a,e,40),a.appendU8(252),a.appendU8(11),a.appendU8(0);break}case 143:case 145:case 227:case 229:case 144:case 146:case 129:case 132:case 133:yi(a,n,e,b)?p=!0:n=0;break;case 538:{const e=Da(n,2),t=Da(n,1);e!==t?(a.local("pLocals"),pi(a,e,n,!0),si(a,t,54)):pi(a,e,n,!1),a.allowNullCheckOptimization&&Qa.set(t,n),$=!0;break}case 638:case 639:{const t=P$1(e+ta(4));a.ptr_const(t),a.callImport("entry"),a.block(64,4),Hs(a,n,1),a.endBlock();break}case 676:L=0;break;case 138:break;case 86:{a.local("pLocals");const e=Da(n,2),r=li(a,e),o=Da(n,1),s=Da(n,3);r||He$1(`${t}: Expected local ${e} to have address taken flag`),ai(a,e,s),si(a,o,54),qa.set(o,{type:"ldloca",offset:e}),$=!0;break}case 272:case 300:case 301:case 556:{a.local("pLocals");let t=Va(e,Da(n,2));300===b&&(t=o$1.mono_jiterp_imethod_to_ftnptr(t)),a.ptr_const(t),si(a,Da(n,1),54);break}case 305:{const t=Va(e,Da(n,3));oi(a,Da(n,1),40),oi(a,Da(n,2),40),a.ptr_const(t),a.callImport("value_copy");break}case 306:{const e=Da(n,3);oi(a,Da(n,1),40),oi(a,Da(n,2),40),Zs(a,e);break}case 307:{const e=Da(n,3);ai(a,Da(n,1),e),pi(a,Da(n,2),n,!0),Zs(a,e);break}case 308:{const t=Va(e,Da(n,3));oi(a,Da(n,1),40),ai(a,Da(n,2),0),a.ptr_const(t),a.callImport("value_copy");break}case 309:{const e=Da(n,3);oi(a,Da(n,1),40),ai(a,Da(n,2),0),Zs(a,e);break}case 540:a.local("pLocals"),pi(a,Da(n,2),n,!0),a.appendU8(40),a.appendMemarg(ta(2),2),si(a,Da(n,1),54);break;case 539:{a.block(),oi(a,Da(n,3),40),a.local("index",34);let e="cknull_ptr";a.options.zeroPageOptimization&&ia()?(fa(8,1),oi(a,Da(n,2),40),e="src_ptr",a.local(e,34)):pi(a,Da(n,2),n,!0),a.appendU8(40),a.appendMemarg(ta(2),2),a.appendU8(72),a.local("index"),a.i32_const(0),a.appendU8(78),a.appendU8(113),a.appendU8(13),a.appendULeb(0),Hs(a,n,11),a.endBlock(),a.local("pLocals"),a.local("index"),a.i32_const(2),a.appendU8(108),a.local(e),a.appendU8(106),a.appendU8(47),a.appendMemarg(ta(3),1),si(a,Da(n,1),54);break}case 342:case 343:{const e=Fa(n,4);a.block(),oi(a,Da(n,3),40),a.local("index",34);let t="cknull_ptr";342===b?pi(a,Da(n,2),n,!0):(ai(a,Da(n,2),0),t="src_ptr",a.local(t,34)),a.appendU8(40),a.appendMemarg(ta(7),2),a.appendU8(73),a.local("index"),a.i32_const(0),a.appendU8(78),a.appendU8(113),a.appendU8(13),a.appendULeb(0),Hs(a,n,18),a.endBlock(),a.local("pLocals"),a.local(t),a.appendU8(40),a.appendMemarg(ta(8),2),a.local("index"),a.i32_const(e),a.appendU8(108),a.appendU8(106),si(a,Da(n,1),54);break}case 664:a.block(),oi(a,Da(n,3),40),a.local("count",34),a.i32_const(0),a.appendU8(78),a.appendU8(13),a.appendULeb(0),Hs(a,n,18),a.endBlock(),ai(a,Da(n,1),16),a.local("dest_ptr",34),oi(a,Da(n,2),40),a.appendU8(54),a.appendMemarg(0,0),a.local("dest_ptr"),a.local("count"),a.appendU8(54),a.appendMemarg(4,0);break;case 577:ai(a,Da(n,1),4),ai(a,Da(n,2),4),a.callImport("ld_del_ptr");break;case 73:ai(a,Da(n,1),4),a.ptr_const(Ma(n,2)),a.callImport("ldtsflda");break;case 663:a.block(),ai(a,Da(n,1),4),ai(a,Da(n,2),0),a.callImport("gettype"),a.appendU8(13),a.appendULeb(0),Hs(a,n,2),a.endBlock();break;case 660:{const t=Va(e,Da(n,4));a.ptr_const(t),ai(a,Da(n,1),4),ai(a,Da(n,2),0),ai(a,Da(n,3),0),a.callImport("hasflag");break}case 669:{const e=ta(1);a.local("pLocals"),pi(a,Da(n,2),n,!0),a.i32_const(e),a.appendU8(106),si(a,Da(n,1),54);break}case 661:a.local("pLocals"),ai(a,Da(n,2),0),a.callImport("hashcode"),si(a,Da(n,1),54);break;case 662:a.local("pLocals"),ai(a,Da(n,2),0),a.callImport("try_hash"),si(a,Da(n,1),54);break;case 665:a.local("pLocals"),ai(a,Da(n,2),0),a.callImport("hascsize"),si(a,Da(n,1),54);break;case 670:a.local("pLocals"),oi(a,Da(n,2),40),a.local("math_lhs32",34),oi(a,Da(n,3),40),a.appendU8(115),a.i32_const(2),a.appendU8(116),a.local("math_rhs32",33),a.local("math_lhs32"),a.i32_const(327685),a.appendU8(106),a.i32_const(10485920),a.appendU8(114),a.i32_const(1703962),a.appendU8(106),a.i32_const(-8388737),a.appendU8(114),a.local("math_rhs32"),a.appendU8(113),a.appendU8(69),si(a,Da(n,1),54);break;case 541:case 542:a.block(),ai(a,Da(n,1),4),ai(a,Da(n,2),0),a.callImport(541===b?"array_rank":"a_elesize"),a.appendU8(13),a.appendULeb(0),Hs(a,n,2),a.endBlock();break;case 289:case 290:{const t=Va(e,Da(n,3)),r=o$1.mono_jiterp_is_special_interface(t),s=289===b,i=Da(n,1);if(!t){$c(a.traceIndex,0,0,"null-klass"),n=0;continue}a.block(),a.options.zeroPageOptimization&&ia()?(oi(a,Da(n,2),40),a.local("dest_ptr",34),fa(8,1)):(a.block(),oi(a,Da(n,2),40),a.local("dest_ptr",34),a.appendU8(13),a.appendULeb(0),a.local("pLocals"),a.i32_const(0),si(a,i,54),a.appendU8(12),a.appendULeb(1),a.endBlock(),a.local("dest_ptr")),r&&a.local("dest_ptr"),a.appendU8(40),a.appendMemarg(ta(14),0),a.ptr_const(t),a.callImport(r?"imp_iface_s":"imp_iface"),s&&(a.local("dest_ptr"),a.appendU8(69),a.appendU8(114)),a.block(64,4),a.local("pLocals"),a.local("dest_ptr"),si(a,i,54),a.appendU8(5),s?Hs(a,n,19):(a.local("pLocals"),a.i32_const(0),si(a,i,54)),a.endBlock(),a.endBlock();break}case 291:case 292:case 287:case 288:{const t=Va(e,Da(n,3)),r=291===b||292===b,o=287===b||291===b,s=Da(n,1);if(!t){$c(a.traceIndex,0,0,"null-klass"),n=0;continue}a.block(),a.options.zeroPageOptimization&&ia()?(oi(a,Da(n,2),40),a.local("dest_ptr",34),fa(8,1)):(a.block(),oi(a,Da(n,2),40),a.local("dest_ptr",34),a.appendU8(13),a.appendULeb(0),a.local("pLocals"),a.i32_const(0),si(a,s,54),a.appendU8(12),a.appendULeb(1),a.endBlock(),a.local("dest_ptr")),a.appendU8(40),a.appendMemarg(ta(14),0),a.appendU8(40),a.appendMemarg(ta(15),0),r&&a.local("src_ptr",34),a.ptr_const(t),a.appendU8(70),a.block(64,4),a.local("pLocals"),a.local("dest_ptr"),si(a,s,54),a.appendU8(5),r?(a.local("src_ptr"),a.ptr_const(t),a.callImport("hasparent"),o&&(a.local("dest_ptr"),a.appendU8(69),a.appendU8(114)),a.block(64,4),a.local("pLocals"),a.local("dest_ptr"),si(a,s,54),a.appendU8(5),o?Hs(a,n,19):(a.local("pLocals"),a.i32_const(0),si(a,s,54)),a.endBlock()):(ai(a,Da(n,1),4),a.local("dest_ptr"),a.ptr_const(t),a.i32_const(b),a.callImport("castv2"),a.appendU8(69),a.block(64,4),Hs(a,n,19),a.endBlock()),a.endBlock(),a.endBlock();break}case 295:case 296:a.ptr_const(Va(e,Da(n,3))),ai(a,Da(n,1),4),ai(a,Da(n,2),0),a.i32_const(296===b?1:0),a.callImport("box");break;case 299:{const t=Va(e,Da(n,3)),r=ta(17),o=Da(n,1),s=P$1(t+r)>>>0;if(!t||!s){$c(a.traceIndex,0,0,"null-klass"),n=0;continue}a.options.zeroPageOptimization&&ia()?(oi(a,Da(n,2),40),a.local("dest_ptr",34),fa(8,1)):(pi(a,Da(n,2),n,!0),a.local("dest_ptr",34)),a.appendU8(40),a.appendMemarg(ta(14),0),a.appendU8(40),a.appendMemarg(ta(15),0),a.local("src_ptr",34),a.appendU8(40),a.appendMemarg(r,0),a.ptr_const(s),a.appendU8(70),a.local("src_ptr"),a.appendU8(45),a.appendMemarg(ta(16),0),a.appendU8(69),a.appendU8(113),a.block(64,4),a.local("pLocals"),a.local("dest_ptr"),a.i32_const(ta(18)),a.appendU8(106),si(a,o,54),a.appendU8(5),Hs(a,n,21),a.endBlock();break}case 294:a.block(),ai(a,Da(n,1),4),oi(a,Da(n,2),40),a.callImport("newstr"),a.appendU8(13),a.appendULeb(0),Hs(a,n,17),a.endBlock();break;case 293:{a.block(),ai(a,Da(n,1),4);const t=Va(e,Da(n,3));a.ptr_const(t),oi(a,Da(n,2),40),a.callImport("newarr"),a.appendU8(13),a.appendULeb(0),Hs(a,n,17),a.endBlock();break}case 283:a.block(),ai(a,Da(n,1),4),a.ptr_const(Va(e,Da(n,2))),a.callImport("newobj_i"),a.appendU8(13),a.appendULeb(0),Hs(a,n,17),a.endBlock();break;case 282:case 284:case 544:case 543:p?(qs(a,n,j,15),u=!0,L=0):n=0;break;case 546:case 547:case 548:case 549:case 545:p?(qs(a,n,j,545==b?22:15),u=!0):n=0;break;case 137:case 134:Hs(a,n,16),u=!0;break;case 130:case 131:Hs(a,n,26),u=!0;break;case 136:if(a.callHandlerReturnAddresses.length>0&&a.callHandlerReturnAddresses.length<=3){const t=Wa(e,Da(n,1));a.local("pLocals"),a.appendU8(40),a.appendMemarg(t,0),a.local("index",33);for(let e=0;e<a.callHandlerReturnAddresses.length;e++){const t=a.callHandlerReturnAddresses[e];a.local("index"),a.ptr_const(t),a.appendU8(70),a.cfg.branch(t,t<n,1);}Hs(a,n,25);}else n=0;break;case 135:case 635:case 636:n=0;break;case 633:case 634:Ws(a,n,b);break;case 493:case 498:case 494:case 496:case 503:case 495:case 502:case 497:a.block(),ai(a,Da(n,1),8),ai(a,Da(n,2),0),a.i32_const(b),a.callImport("conv"),a.appendU8(13),a.appendULeb(0),Hs(a,n,13),a.endBlock();break;case 456:case 457:case 462:case 463:{const e=456===b||462===b,t=462===b||463===b,r=t?0x8000000000000000:2147483648,o=e?"temp_f32":"temp_f64";a.local("pLocals"),oi(a,Da(n,2),e?42:43),a.local(o,34),a.appendU8(e?139:153),a.appendU8(e?67:68),e?a.appendF32(r):a.appendF64(r),a.appendU8(e?93:99),a.block(t?126:127,4),a.local(o),a.appendU8(wa[b]),a.appendU8(5),a.appendU8(t?66:65),a.appendBoundaryValue(t?64:32,-1),a.endBlock(),si(a,Da(n,1),t?55:54);break}case 529:case 530:{const e=529===b;a.local("pLocals"),oi(a,Da(n,2),e?40:41);const t=Fa(n,3),r=Fa(n,4);e?a.i32_const(t):a.i52_const(t),a.appendU8(e?106:124),e?a.i32_const(r):a.i52_const(r),a.appendU8(e?108:126),si(a,Da(n,1),e?54:55);break}case 650:case 651:{const e=651===b;a.local("pLocals"),oi(a,Da(n,2),e?41:40),e?a.i52_const(1):a.i32_const(1),a.appendU8(e?132:114),a.appendU8(e?121:103),e&&a.appendU8(167),a.i32_const(e?63:31),a.appendU8(115),si(a,Da(n,1),54);break}case 531:case 532:{const e=531===b,t=e?40:41,r=e?54:55;a.local("pLocals"),oi(a,Da(n,2),t),oi(a,Da(n,3),t),e?a.i32_const(31):a.i52_const(63),a.appendU8(e?113:131),a.appendU8(e?116:134),si(a,Da(n,1),r);break}case 591:case 618:{const e=618===b,t=e?42:43,r=e?56:57;a.local("pLocals"),oi(a,Da(n,2),t),oi(a,Da(n,3),t),oi(a,Da(n,4),t),a.callImport(e?"fmaf":"fma"),si(a,Da(n,1),r);break}default:b>=3&&b<=12||b>=509&&b<=510?p||a.options.countBailouts?(Hs(a,n,14),u=!0):n=0:b>=13&&b<=21?ui(a,n,b)?$=!0:n=0:b>=74&&b<=85?di(a,n,b)||(n=0):b>=344&&b<=427?mi(a,n,b)||(n=0):ka[b]?hi(a,n,b)||(n=0):Ua[b]?wi(a,n,e,b)?p=!0:n=0:b>=23&&b<=49?fi(a,e,n,b)||(n=0):b>=50&&b<=73?_i(a,e,n,b)||(n=0):b>=87&&b<=127?Si(a,n,b)||(n=0):b>=579&&b<=632?ki(a,n,b)||(n=0):b>=315&&b<=341?Ui(a,e,n,b)||(n=0):b>=227&&b<=270?a.branchTargets.size>0?(qs(a,n,j,8),u=!0):n=0:b>=652&&b<=659?(a.containsSimd=!0,Ei(a,n,b,T,v,U)?$=!0:n=0):b>=559&&b<=571?(a.containsAtomics=!0,ji(a,n,b)||(n=0)):0===L||(n=0);}if(n){if(!$){const e=n+2;for(let t=0;t<w;t++)Ka(O$1(e+2*t));}if(cc.dumpTraces||i){let e=`${n.toString(16)} ${T} `;const t=n+2,r=t+2*w;for(let t=0;t<y;t++)0!==t&&(e+=", "),e+=O$1(r+2*t);w>0&&(e+=" -> ");for(let n=0;n<w;n++)0!==n&&(e+=", "),e+=O$1(t+2*n);a.traceBuf.push(e);}L>0&&(p?m++:_++,f+=L),(n+=2*k)<=s&&(h=n);}else i&&Ve$1(`instrumented trace ${t} aborted for opcode ${T} @${E.toString(16)}`),$c(a.traceIndex,0,0,b);}for(;a.activeBlocks>0;)a.endBlock();return a.cfg.exitIp=h,a.containsSimd&&(f+=10240),f}(e,d,n,r,u,p,y,c),s=i>=cc.minimumTraceValue,p.cfg.generate()})),p.emitImportsAndFunctions(!1),!s)return g&&"end-of-body"===g.abortReason&&(g.abortReason="trace-too-small"),0;_=Vs();const f=p.getArrayView();if(fa(6,f.length),f.length>=p.options.maxModuleSize)return We$1(`Jiterpreter generated too much code (${f.length} bytes) for trace ${d}. Please report this issue.`),0;const h=new WebAssembly.Module(f),w=p.getWasmImports(),k=new WebAssembly.Instance(h,w).exports[d];let S;m=!1,l?(Gs().set(l,k),S=l):(S=Js(0,k),0===S&&(lc=!0));const v=da(1);return p.options.enableStats&&v&&v%500==0&&Lc(!0),S}catch(e){h=true,m=false;let t=p.containsSimd?" (simd)":"";return p.containsAtomics&&(t+=" (atomics)"),He$1(`${i||d}${t} code generation failed: ${e} ${e.stack}`),Ks(),0}finally{const e=Vs();if(_?(fa(11,_-f),fa(12,e-_)):fa(11,e-f),h||!m&&cc.dumpTraces||b){if(h||cc.dumpTraces||b)for(let e=0;e<p.traceBuf.length;e++)Ve$1(p.traceBuf[e]);Ve$1(`// ${i||d} generated, blob follows //`);let e="",t=0;try{for(;p.activeBlocks>0;)p.endBlock();p.inSection&&p.endSection();}catch(e){}const n=p.getArrayView(false,true);for(let r=0;r<n.length;r++){const o=n[r];o<16&&(e+="0"),e+=o.toString(16),e+=" ",e.length%10==0&&(Ve$1(`${t}\t${e}`),e="",t=r+1);}Ve$1(`${t}\t${e}`),Ve$1("// end blob //");}}}(e,u,n,s,a,r,l,d,c);return f?(fa(1,1),p.fnPtr=f,f):cc.estimateHeat?0:1},function(e){const t=Ci[e=(-2&e)>>>0];if(t){if(Fi||(Fi=_a()),t.hitCount++,t.hitCount===Fi.interpEntryFlushThreshold)Mi();else if(t.hitCount!==Fi.interpEntryHitCount)return;o$1.mono_jiterp_tlqueue_add(1,e)>=4?Mi():Oi>0||"function"==typeof globalThis.setTimeout&&(Oi=globalThis.setTimeout((()=>{Oi=0,Mi();}),10));}},function(e,t,n,r,o,s,a,i){if(n>16)return 0;const c=new Pi(e>>>=0,t>>>=0,n,r>>>=0,o,s,a,i);Ni||(Ni=Gs());const l=Ni.get(i),p=(s?a?29:20:a?11:2)+n;return c.result=Js(p,l),Ci[e]=c,c.result},function(e,t,n,r,s){e>>>=0,t>>>=0,r>>>=0;const a=P$1(0+(n>>>=0)),i=Qi[a];if(i)return void(i.result>0?o$1.mono_jiterp_register_jit_call_thunk(n,i.result):(i.queue.push(n),i.queue.length>12&&ec()));const c=new Zi(e,t,n,r,0!==s);Qi[a]=c;const l=o$1.mono_jiterp_tlqueue_add(0,e);let p=Yi[e];p||(p=Yi[e]=[]),p.push(c),l>=6&&ec();},function(e,t,n,r,s){t>>>=0,n>>>=0,r>>>=0,s>>>=0;const a=Ki(e);try{a(t,n,r,s);}catch(e){const t=Ke$1.wasmExports.__cpp_exception,n=t instanceof WebAssembly.Tag;if(n&&!(e instanceof WebAssembly.Exception&&e.is(t)))throw e;if(i=s,Ke$1.HEAPU32[i>>>2]=1,n){const n=e.getArg(t,0);o$1.mono_jiterp_begin_catch(n),o$1.mono_jiterp_end_catch();}else {if("number"!=typeof e)throw e;o$1.mono_jiterp_begin_catch(e),o$1.mono_jiterp_end_catch();}}var i;},ec,function(e,t,n){e>>>=0,t>>>=0,ct$1.emscriptenBuildOptions.enableDevToolsProfiler&&function(e){Mt.delete(e);}(e),delete gc[n],function(e){delete Ci[e];}(t),function(e){const t=Yi[e];if(t){for(let e=0;e<t.length;e++)delete Qi[t[e].addr];delete Yi[e];}}(e);},function(){return globalThis.performance.now()},function(e,t){const n=st$1?{start:t}:{startTime:t};let r=Mt.get(e);if(!r){const t=a$1.mono_wasm_method_get_name_ex(e);r=Le$1(t),Mt.set(e,r),m$1(t);}globalThis.performance.measure(r,n);},function(e,t,n,r,o){const s=n?Le$1(n):"<no message>",a=!!r,i=e?Le$1(e):"",c=o,l=t?Le$1(t):"",p=`[MONO] ${s}`;if(et$1.logging&&"function"==typeof et$1.logging.trace)et$1.logging.trace(i,l,p,a,c);else switch(l){case "critical":case "error":{const e=p+"\n"+(new Error).stack;lt$1.exitReason||(lt$1.exitReason=e),console.error(Qe$1(e));}break;case "warning":console.warn(p);break;case "message":default:console.log(p);break;case "info":console.info(p);break;case "debug":console.debug(p);}},function(e){wt=lt$1.config.mainAssemblyName+".dll",kt=e,console.assert(true,`Adding an entrypoint breakpoint ${wt} at method token  ${kt}`);debugger},function(e,t){if(!globalThis.crypto||!globalThis.crypto.getRandomValues)return  -1;e>>>=0;const n=K$1(),r=n.subarray(e,e+t);(n.buffer,false);const s=r;for(let e=0;e<t;e+=65536){const n=s.subarray(e,e+Math.min(t-e,65536));globalThis.crypto.getRandomValues(n);}return 0},Qc,function(){console.clear();},zr,function(e){gr(),e=oe$1(e,0);try{return function(e){gr();const t=Ft(),r=zn(e);2!==r&&mt(!1,`Signature version ${r} mismatch.`);const o=function(e){e||mt(!1,"Null signatures");const t=V$1(e+16);if(0===t)return null;const n=V$1(e+20);return t||mt(!1,"Null name"),Re$1(e+t,e+t+n)}(e),s=function(e){e||mt(!1,"Null signatures");const t=V$1(e+24);return 0===t?null:Re$1(e+t,e+t+V$1(e+28))}(e),a=function(e){return e||mt(!1,"Null signatures"),V$1(e+8)}(e);lt$1.diagnosticTracing&&ze$1(`Binding [JSImport] ${o} from ${s} module`);const i=function(e,t){e&&"string"==typeof e||mt(!1,"function_name must be string");let n={};const r=e.split(".");t?(n=mr.get(t),n||mt(!1,`ES6 module ${t} was not imported yet, please call JSHost.ImportAsync() first in order to invoke ${e}.`)):"INTERNAL"===r[0]?(n=et$1,r.shift()):"globalThis"===r[0]&&(n=globalThis,r.shift());for(let t=0;t<r.length-1;t++){const o=r[t],s=n[o];if(!s)throw new Error(`${o} not found while looking up ${e}`);n=s;}const o=n[r[r.length-1]];if("function"!=typeof o)throw new Error(`${e} must be a Function but was ${typeof o}`);return o.bind(n)}(o,s),c=Mn(e),l=new Array(c),p=new Array(c);let u=!1;for(let t=0;t<c;t++){const n=Nn(e,t+2),r=On(n),o=Vt(n,r,t+2);o||mt(!1,"ERR42: argument marshaler must be resolved"),l[t]=o,23===r&&(p[t]=e=>{e&&e.dispose();},u=!0);}const d=Nn(e,1),f=On(d),_=to(d,f,1),m=26==f,h=20==f||30==f,g={fn:i,fqn:s+":"+o,args_count:c,arg_marshalers:l,res_converter:_,has_cleanup:u,arg_cleanup:p,is_discard_no_wait:m,is_async:h,isDisposed:!1};let b;b=h||m||u?ir(g):0!=c||_?1!=c||_?1==c&&_?function(e){const t=e.fn,r=e.arg_marshalers[0],o=e.res_converter,s=e.fqn;return e=null,function(a){const i=Ft();try{n$1&&e.isDisposed;const s=r(a),i=t(s);o(a,i);}catch(e){ko(a,e);}finally{Pt(i,"mono.callCsFunction:",s);}}}(g):2==c&&_?function(e){const t=e.fn,r=e.arg_marshalers[0],o=e.arg_marshalers[1],s=e.res_converter,a=e.fqn;return e=null,function(i){const c=Ft();try{n$1&&e.isDisposed;const a=r(i),c=o(i),l=t(a,c);s(i,l);}catch(e){ko(i,e);}finally{Pt(c,"mono.callCsFunction:",a);}}}(g):ir(g):function(e){const t=e.fn,r=e.arg_marshalers[0],o=e.fqn;return e=null,function(s){const a=Ft();try{n$1&&e.isDisposed;const o=r(s);t(o);}catch(e){ko(s,e);}finally{Pt(a,"mono.callCsFunction:",o);}}}(g):function(e){const t=e.fn,r=e.fqn;return e=null,function(o){const s=Ft();try{n$1&&e.isDisposed,t();}catch(e){ko(o,e);}finally{Pt(s,"mono.callCsFunction:",r);}}}(g);let y=b;y[In]=g,ar[a]=y,Pt(t,"mono.bindJsFunction:",o);}(e),0}catch(e){return Ne$1(function(e){let t="unknown exception";if(e){t=e.toString();const n=e.stack;n&&(n.startsWith(t)?t=n:t+="\n"+n),t=Xe$1(t);}return t}(e))}},function(e,t){!function(e,t){lt$1.assert_runtime_running();const n=Pr(e);n&&"function"==typeof n&&n[xn]||mt(false,`Bound function handle expected ${e}`),n(t=oe$1(t,0));}(e,t);},function(e,t){lt$1.assert_runtime_running(),t=oe$1(t,0);const n=ar[e];n||mt(false,`Imported function handle expected ${e}`),n(t);},function(e){br((()=>function(e){if(!lt$1.is_runtime_running())return void(lt$1.diagnosticTracing&&ze$1("This promise resolution/rejection can't be propagated to managed code, mono runtime already exited."));const t=Rn(e=oe$1(e,0),0),r=n$1;try{lt$1.assert_runtime_running();const n=Rn(e,1),o=Rn(e,2),s=Rn(e,3),a=Vn(o),i=Yn(o),c=Pr(i);c||mt(!1,`Cannot find Promise for JSHandle ${i}`),c.resolve_or_reject(a,i,s),r||(Hn(n,1),Hn(t,0));}catch(e){ko(t,e);}}(e)));},function(e){br((()=>function(e){if(!lt$1.is_runtime_running())return void(lt$1.diagnosticTracing&&ze$1("This promise can't be canceled, mono runtime already exited."));const t=Gr(e);t||mt(false,`Expected Promise for GCHandle ${e}`),t.cancel();}(e)));},function(e,t,n,r,o,s,a){try{const i=Re$1(n,n+2*r),c=Mc(i);if(!c&&i)return Be$1(o,o+2*i.length,i),T$1(a,i.length),0;const l=Mc(Re$1(e,e+2*t));if(!c||!l)throw new Error(`Locale or culture name is null or empty. localeName=${c}, cultureName=${l}`);const p=c.split("-");let u,d;try{const e=p.length>1?p.pop():void 0;d=e?new Intl.DisplayNames([l],{type:"region"}).of(e):void 0;const t=p.join("-");u=new Intl.DisplayNames([l],{type:"language"}).of(t);}catch(e){if(!(e instanceof RangeError))throw e;try{u=new Intl.DisplayNames([l],{type:"language"}).of(c);}catch(e){if(e instanceof RangeError&&i)return Be$1(o,o+2*i.length,i),T$1(a,i.length),0;throw e}}const f={LanguageName:u,RegionName:d},_=Object.values(f).join("##");if(!_)throw new Error(`Locale info for locale=${c} is null or empty.`);if(_.length>s)throw new Error(`Locale info for locale=${c} exceeds length of ${s}.`);return Be$1(o,o+2*_.length,_),T$1(a,_.length),0}catch(e){return T$1(a,-1),Ne$1(e.toString())}},function(e){return pt.ds_rt_websocket_create(e)},function(e,t,n){return pt.ds_rt_websocket_send(e,t,n)},function(e){return pt.ds_rt_websocket_poll(e)},function(e,t,n){return pt.ds_rt_websocket_recv(e,t,n)},function(e){return pt.ds_rt_websocket_close(e)}];async function Vc(e,t){try{const n=await Wc(e,t);return lt$1.mono_exit(n),n}catch(e){try{lt$1.mono_exit(1,e);}catch(e){}return e&&"number"==typeof e.status?e.status:1}}async function Wc(e,t){null!=e&&""!==e||(e=lt$1.config.mainAssemblyName)||mt(false,"Null or empty config.mainAssemblyName"),null==t&&(t=ct$1.config.applicationArguments),null==t&&(t=tt$1?(await import(/*! webpackIgnore: true */'process')).argv.slice(2):[]),function(e,t){const n=t.length+1,r=_$1(4*n);let s=0;Ke$1.setValue(r+4*s,o$1.mono_wasm_strdup(e),"i32"),s+=1;for(let e=0;e<t.length;++e)Ke$1.setValue(r+4*s,o$1.mono_wasm_strdup(t[e]),"i32"),s+=1;o$1.mono_wasm_set_main_args(n,r);}(e,t),lt$1.config.mainAssemblyName=e,-1==ct$1.waitForDebugger&&(Ve$1("waiting for debugger..."),await new Promise((e=>{const t=setInterval((()=>{1==ct$1.waitForDebugger&&(clearInterval(t),e());}),100);})));try{return Ke$1.runtimeKeepalivePush(),await new Promise((e=>globalThis.setTimeout(e,0))),await function(e,t,n){lt$1.assert_runtime_running();const r=Ke$1.stackSave();try{const r=Ln(5),o=Rn(r,1),s=Rn(r,2),a=Rn(r,3),i=Rn(r,4);fo(s,$e$1(e)),To(a,t&&!t.length?void 0:t,15),ro(i,n);let c=an(o,0,Xt);return kn(ct$1.managedThreadTID,wn.CallEntrypoint,r),c=cn(r,Xt,c),null==c&&(c=Promise.resolve(0)),c[Fr]=!0,c}finally{lt$1.is_runtime_running()&&Ke$1.stackRestore(r);}}(e,t,1==ct$1.waitForDebugger)}finally{Ke$1.runtimeKeepalivePop();}}function Hc(e){ct$1.runtimeReady&&(ct$1.runtimeReady=false,o$1.mono_wasm_exit(e));}function qc(e){if(lt$1.exitReason=e,ct$1.runtimeReady){ct$1.runtimeReady=false;const t=Qe$1(e);Ke$1.abort(t);}throw e}var Gc,Jc;const Xc=2147483647&(null!==(Jc=null===(Gc=globalThis.performance)||void 0===Gc?void 0:Gc.timeOrigin)&&void 0!==Jc?Jc:Date.now());function Qc(){return Xc}async function Yc(e){e.out||(e.out=console.log.bind(console)),e.err||(e.err=console.error.bind(console)),e.print||(e.print=e.out),e.printErr||(e.printErr=e.err),lt$1.out=e.print,lt$1.err=e.printErr,await async function(){var e;if(tt$1){if(globalThis.performance===Ao){const{performance:e}=et$1.require("perf_hooks");globalThis.performance=e;}if(et$1.process=await import(/*! webpackIgnore: true */'process'),globalThis.crypto||(globalThis.crypto={}),!globalThis.crypto.getRandomValues){let e;try{e=et$1.require("node:crypto");}catch(e){}e?e.webcrypto?globalThis.crypto=e.webcrypto:e.randomBytes&&(globalThis.crypto.getRandomValues=t=>{t&&t.set(e.randomBytes(t.length));}):globalThis.crypto.getRandomValues=()=>{throw new Error("Using node without crypto support. To enable current operation, either provide polyfill for 'globalThis.crypto.getRandomValues' or enable 'node:crypto' module.")};}}ct$1.subtle=null===(e=globalThis.crypto)||void 0===e?void 0:e.subtle;}();}function Zc(e){const t=Ft();e.locateFile||(e.locateFile=e.__locateFile=e=>lt$1.scriptDirectory+e),e.mainScriptUrlOrBlob=lt$1.scriptUrl;const s=e.instantiateWasm,i=e.preInit?"function"==typeof e.preInit?[e.preInit]:e.preInit:[],l=e.preRun?"function"==typeof e.preRun?[e.preRun]:e.preRun:[],p=e.postRun?"function"==typeof e.postRun?[e.postRun]:e.postRun:[],u=e.onRuntimeInitialized?e.onRuntimeInitialized:()=>{};e.instantiateWasm=(e,t)=>function(e,t,n){const r=Ft();if(n){const o=n(e,((e,n)=>{Pt(r,"mono.instantiateWasm"),ct$1.afterInstantiateWasm.promise_control.resolve(),t(e,n);}));return o}return async function(e,t){try{await lt$1.afterConfigLoaded,lt$1.diagnosticTracing&&ze$1("instantiate_wasm_module"),await ct$1.beforePreInit.promise,Ke$1.addRunDependency("instantiate_wasm_module"),await async function(){const e=lt$1.simd(),t=lt$1.relaxedSimd(),n=lt$1.exceptions();ct$1.featureWasmSimd=await e,ct$1.featureWasmRelaxedSimd=await t,ct$1.featureWasmEh=await n,ct$1.emscriptenBuildOptions.wasmEnableSIMD&&(ct$1.featureWasmSimd||mt(!1,"This browser/engine doesn't support WASM SIMD. Please use a modern version. See also https://aka.ms/dotnet-wasm-features")),ct$1.emscriptenBuildOptions.wasmEnableEH&&(ct$1.featureWasmEh||mt(!1,"This browser/engine doesn't support WASM exception handling. Please use a modern version. See also https://aka.ms/dotnet-wasm-features"));}(),function(e){const t=e.env||e.a;if(!t)return void We$1("WARNING: Neither imports.env or imports.a were present when instantiating the wasm module. This likely indicates an emscripten configuration issue.");const n=new Array(zc.length);for(const e in t){const r=t[e];if("function"==typeof r&&-1!==r.toString().indexOf("runtime_idx"))try{const{runtime_idx:t}=r();if(void 0!==n[t])throw new Error(`Duplicate runtime_idx ${t}`);n[t]=e;}catch(e){}}for(const[e,r]of zc.entries()){const o=n[e];if(void 0!==o){if("function"!=typeof t[o])throw new Error(`Expected ${o} to be a function`);t[o]=r;}}}(e);const n=await lt$1.wasmCompilePromise.promise;t(await WebAssembly.instantiate(n,e),n),lt$1.diagnosticTracing&&ze$1("instantiate_wasm_module done"),ct$1.afterInstantiateWasm.promise_control.resolve();}catch(e){throw He$1("instantiate_wasm_module() failed",e),lt$1.mono_exit(1,e),e}Ke$1.removeRunDependency("instantiate_wasm_module");}(e,t),[]}(e,t,s),e.preInit=[()=>function(e){Ke$1.addRunDependency("mono_pre_init");const t=Ft();try{Ke$1.addRunDependency("mono_wasm_pre_init_essential"),lt$1.diagnosticTracing&&ze$1("mono_wasm_pre_init_essential"),lt$1.gitHash!==ct$1.gitHash&&We$1(`The version of dotnet.runtime.js ${ct$1.gitHash} is different from the version of dotnet.js ${lt$1.gitHash}!`),lt$1.gitHash!==ct$1.emscriptenBuildOptions.gitHash&&We$1(`The version of dotnet.native.js ${ct$1.emscriptenBuildOptions.gitHash}  is different from the version of dotnet.js ${lt$1.gitHash}!`),n$1!==ct$1.emscriptenBuildOptions.wasmEnableThreads&&We$1(`The threads of dotnet.native.js ${ct$1.emscriptenBuildOptions.wasmEnableThreads} is different from the version of dotnet.runtime.js ${n$1}!`),function(){const e=[...r$1];for(const t of e){const e=o$1,[n,r,s,a,i]=t,l="function"==typeof n;if(!0===n||l)e[r]=function(...t){!l||!n()||mt(!1,`cwrap ${r} should not be called when binding was skipped`);const o=c$1(r,s,a,i);return e[r]=o,o(...t)};else {const t=c$1(r,s,a,i);e[r]=t;}}}(),s=et$1,Object.assign(s,{mono_wasm_exit:o$1.mono_wasm_exit,mono_wasm_profiler_init_aot:a$1.mono_wasm_profiler_init_aot,mono_wasm_profiler_init_browser_devtools:a$1.mono_wasm_profiler_init_browser_devtools,mono_wasm_exec_regression:o$1.mono_wasm_exec_regression,mono_wasm_print_thread_dump:void 0}),Ke$1.removeRunDependency("mono_wasm_pre_init_essential"),lt$1.diagnosticTracing&&ze$1("preInit"),ct$1.beforePreInit.promise_control.resolve(),e.forEach((e=>e(Ke$1)));}catch(e){throw He$1("user preInint() failed",e),lt$1.mono_exit(1,e),e}var s;(async()=>{try{await async function(){lt$1.diagnosticTracing&&ze$1("mono_wasm_pre_init_essential_async"),Ke$1.addRunDependency("mono_wasm_pre_init_essential_async"),Ke$1.removeRunDependency("mono_wasm_pre_init_essential_async");}(),Pt(t,"mono.preInit");}catch(e){throw lt$1.mono_exit(1,e),e}ct$1.afterPreInit.promise_control.resolve(),Ke$1.removeRunDependency("mono_pre_init");})();}(i)],e.preRun=[()=>async function(e){Ke$1.addRunDependency("mono_pre_run_async");try{await ct$1.afterInstantiateWasm.promise,await ct$1.afterPreInit.promise,lt$1.diagnosticTracing&&ze$1("preRunAsync");const t=Ft();e.map((e=>e(Ke$1))),Pt(t,"mono.preRun");}catch(e){throw He$1("preRunAsync() failed",e),lt$1.mono_exit(1,e),e}ct$1.afterPreRun.promise_control.resolve(),Ke$1.removeRunDependency("mono_pre_run_async");}(l)],e.onRuntimeInitialized=()=>async function(e){try{await ct$1.afterPreRun.promise,lt$1.diagnosticTracing&&ze$1("onRuntimeInitialized"),ct$1.nativeExit=Hc,ct$1.nativeAbort=qc;const t=Ft();if(ct$1.beforeOnRuntimeInitialized.promise_control.resolve(),await ct$1.coreAssetsInMemory.promise,ct$1.config.virtualWorkingDirectory){const e=Ke$1.FS,t=ct$1.config.virtualWorkingDirectory;try{const n=e.stat(t);n?n&&e.isDir(n.mode)||mt(!1,`FS.chdir: ${t} is not a directory`):Ke$1.FS_createPath("/",t,!0,!0);}catch(e){Ke$1.FS_createPath("/",t,!0,!0);}e.chdir(t);}ct$1.config.interpreterPgo&&setTimeout(el,1e3*(ct$1.config.interpreterPgoSaveDelay||15)),Ke$1.runtimeKeepalivePush(),n$1||await async function(){try{const t=Ft(),n=ct$1.config.environmentVariables||{};lt$1.diagnosticTracing&&ze$1("Initializing mono runtime");for(const e in n){const t=n[e];if("string"!=typeof t)throw new Error(`Expected environment variable '${e}' to be a string but it was ${typeof t}: '${t}'`);Kc(e,t);}if(ct$1.config.runtimeOptions&&function(e){if(!Array.isArray(e))throw new Error("Expected runtimeOptions to be an array of strings");const t=_$1(4*e.length);let n=0;for(let r=0;r<e.length;++r){const s=e[r];if("string"!=typeof s)throw new Error("Expected runtimeOptions to be an array of strings");Ke$1.setValue(t+4*n,o$1.mono_wasm_strdup(s),"i32"),n+=1;}o$1.mono_wasm_parse_runtime_options(e.length,t);}(ct$1.config.runtimeOptions),ct$1.emscriptenBuildOptions.enableEventPipe){const e="DOTNET_DiagnosticPorts",t="js://ready";n[e]||(n[e]=t,Kc(e,t));}else ct$1.emscriptenBuildOptions.enableAotProfiler?function(e){ct$1.emscriptenBuildOptions.enableAotProfiler||mt(!1,"AOT profiler is not enabled, please use <WasmProfilers>aot;</WasmProfilers> in your project file."),null==e&&(e={}),"writeAt"in e||(e.writeAt="System.Runtime.InteropServices.JavaScript.JavaScriptExports::StopProfile"),"sendTo"in e||(e.sendTo="Interop/Runtime::DumpAotProfileData");const t="aot:write-at-method="+e.writeAt+",send-to-method="+e.sendTo;a$1.mono_wasm_profiler_init_aot(t);}(ct$1.config.aotProfilerOptions||{}):ct$1.emscriptenBuildOptions.enableDevToolsProfiler?function(){ct$1.emscriptenBuildOptions.enableDevToolsProfiler||mt(!1,"DevTools profiler is not enabled, please use <WasmProfilers>browser:callspec=N:Sample</WasmProfilers> in your project file."),Dt=globalThis.performance&&"function"==typeof globalThis.performance.measure;const e=`${ct$1.config.environmentVariables.DOTNET_WasmPerformanceInstrumentation||"callspec=all"}`;a$1.mono_wasm_profiler_init_browser_devtools(e);}():ct$1.emscriptenBuildOptions.enableLogProfiler&&(e=ct$1.config.logProfilerOptions||{},ct$1.emscriptenBuildOptions.enableLogProfiler||mt(!1,"Log profiler is not enabled, please use <WasmProfilers>log;</WasmProfilers> in your project file."),e.takeHeapshot||mt(!1,"Log profiler is not enabled, the takeHeapshot method must be defined in LogProfilerOptions.takeHeapshot"),e.configuration||(e.configuration="log:alloc,output=output.mlpd"),e.takeHeapshot?a$1.mono_wasm_profiler_init_log(`${e.configuration},take-heapshot-method=${e.takeHeapshot}`):a$1.mono_wasm_profiler_init_log(e.configuration));!function(){var e,t,n,r;lt$1.diagnosticTracing&&ze$1("mono_wasm_load_runtime");try{const s=Ft();let a=ct$1.config.debugLevel;null==a&&(a=0,ct$1.config.debugLevel&&(a=0+a)),lt$1.isDebuggingSupported()&&(ct$1.config.resources.corePdb||ct$1.config.resources.pdb)||(a=0);const i=new Map;if(null===(t=null===(e=ct$1.config.runtimeConfig)||void 0===e?void 0:e.runtimeOptions)||void 0===t?void 0:t.configProperties)for(const[e,t]of Object.entries(null===(r=null===(n=ct$1.config.runtimeConfig)||void 0===n?void 0:n.runtimeOptions)||void 0===r?void 0:r.configProperties))i.set(e,""+t);i.set("APP_CONTEXT_BASE_DIRECTORY","/"),i.set("RUNTIME_IDENTIFIER","browser-wasm");const c=i.size,l=[],p=_$1(4*i.size),u=_$1(4*i.size);l.push(p),l.push(u);let d=0;for(const[e,t]of i.entries()){const n=$e$1(e),r=$e$1(t);S$1(p+4*d,n),S$1(u+4*d,r),d++,l.push(n),l.push(r);}o$1.mono_wasm_load_runtime(a,c,p,u);for(const e of l)Ke$1._free(e);Pt(s,"mono.loadRuntime");}catch(e){throw He$1("mono_wasm_load_runtime () failed",e),lt$1.mono_exit(1,e),e}}(),function(){if(ha)return;ha=!0;const e=_a(),t=e.tableSize,n=ct$1.emscriptenBuildOptions.runAOTCompilation?e.tableSize:1,r=ct$1.emscriptenBuildOptions.runAOTCompilation?e.aotTableSize:1,s=t+n+36*r+1,a=Gs();let i=a.length;const c=performance.now();a.grow(s);const l=performance.now();e.enableStats&&Ve$1(`Allocated ${s} function table entries for jiterpreter, bringing total table size to ${a.length}`),i=ma(0,i,t,na("mono_jiterp_placeholder_trace")),i=ma(1,i,n,na("mono_jiterp_placeholder_jit_call"));for(let e=2;e<=37;e++)i=ma(e,i,r,a.get(o$1.mono_jiterp_get_interp_entry_func(e)));const p=performance.now();e.enableStats&&Ve$1(`Growing wasm function table took ${l-c}. Filling table took ${p-l}.`);}(),function(){if(!ct$1.mono_wasm_bindings_is_ready){lt$1.diagnosticTracing&&ze$1("bindings_init"),ct$1.mono_wasm_bindings_is_ready=!0;try{const e=Ft();we$1||("undefined"!=typeof TextDecoder&&(Se$1=new TextDecoder("utf-16le"),ve$1=new TextDecoder("utf-8",{fatal:!1}),Ue$1=new TextDecoder("utf-8"),Te$1=new TextEncoder),we$1=_$1(12)),Ee$1||(Ee$1=function(e){let t;if(de$1.length>0)t=de$1.pop();else {const e=function(){if(null==le$1||!pe$1){le$1=_e$1(ce$1,"js roots"),pe$1=new Int32Array(ce$1),ue$1=ce$1;for(let e=0;e<ce$1;e++)pe$1[e]=ce$1-e-1;}if(ue$1<1)throw new Error("Out of scratch root space");const e=pe$1[ue$1-1];return ue$1--,e}();t=new he$1(le$1,e);}if(void 0!==e);else t.set(0);return t}()),function(){const e="System.Runtime.InteropServices.JavaScript";if(ct$1.runtime_interop_module=o$1.mono_wasm_assembly_load(e),!ct$1.runtime_interop_module)throw "Can't find bindings module assembly: "+e;if(ct$1.runtime_interop_namespace=e,ct$1.runtime_interop_exports_classname="JavaScriptExports",ct$1.runtime_interop_exports_class=o$1.mono_wasm_assembly_find_class(ct$1.runtime_interop_module,ct$1.runtime_interop_namespace,ct$1.runtime_interop_exports_classname),!ct$1.runtime_interop_exports_class)throw "Can't find "+ct$1.runtime_interop_namespace+"."+ct$1.runtime_interop_exports_classname+" class";wn.InstallMainSynchronizationContext=void 0,wn.CallEntrypoint=vn("CallEntrypoint"),wn.BindAssemblyExports=vn("BindAssemblyExports"),wn.ReleaseJSOwnedObjectByGCHandle=vn("ReleaseJSOwnedObjectByGCHandle"),wn.CompleteTask=vn("CompleteTask"),wn.CallDelegate=vn("CallDelegate"),wn.GetManagedStackTrace=vn("GetManagedStackTrace"),wn.LoadSatelliteAssembly=vn("LoadSatelliteAssembly"),wn.LoadLazyAssembly=vn("LoadLazyAssembly");}(),0==Un.size&&(Un.set(21,mn),Un.set(23,gn),Un.set(22,bn),Un.set(3,Ht),Un.set(4,qt),Un.set(5,Gt),Un.set(6,Jt),Un.set(7,Xt),Un.set(8,Qt),Un.set(9,Yt),Un.set(11,Zt),Un.set(12,en),Un.set(10,Kt),Un.set(15,un),Un.set(16,dn),Un.set(27,dn),Un.set(13,fn),Un.set(14,_n),Un.set(17,nn),Un.set(18,nn),Un.set(20,sn),Un.set(29,sn),Un.set(28,sn),Un.set(30,an),Un.set(24,rn),Un.set(25,rn),Un.set(0,tn),Un.set(1,tn),Un.set(2,tn),Un.set(26,tn)),0==Tn.size&&(Tn.set(21,Uo),Tn.set(23,Eo),Tn.set(22,xo),Tn.set(3,ro),Tn.set(4,oo),Tn.set(5,so),Tn.set(6,ao),Tn.set(7,io),Tn.set(8,co),Tn.set(9,lo),Tn.set(10,po),Tn.set(11,uo),Tn.set(12,fo),Tn.set(17,_o),Tn.set(18,mo),Tn.set(15,ho),Tn.set(16,ko),Tn.set(27,ko),Tn.set(13,So),Tn.set(14,vo),Tn.set(20,wo),Tn.set(28,wo),Tn.set(29,wo),Tn.set(24,yo),Tn.set(25,yo),Tn.set(0,bo),Tn.set(2,bo),Tn.set(1,bo),Tn.set(26,bo)),ct$1._i52_error_scratch_buffer=_$1(4),Pt(e,"mono.bindingsInit");}catch(e){throw He$1("Error in bindings_init",e),e}}}(),ct$1.runtimeReady=!0,ct$1.afterMonoStarted.promise_control.resolve(),ct$1.config.interpreterPgo&&await Nc(),Pt(t,"mono.startRuntime");}catch(e){throw He$1("start_runtime() failed",e),lt$1.mono_exit(1,e),e}var e;}(),await async function(){await ct$1.allAssetsInMemory.promise,ct$1.config.assets&&(lt$1.actual_downloaded_assets_count!=lt$1.expected_downloaded_assets_count&&mt(!1,`Expected ${lt$1.expected_downloaded_assets_count} assets to be downloaded, but only finished ${lt$1.actual_downloaded_assets_count}`),lt$1.actual_instantiated_assets_count!=lt$1.expected_instantiated_assets_count&&mt(!1,`Expected ${lt$1.expected_instantiated_assets_count} assets to be in memory, but only instantiated ${lt$1.actual_instantiated_assets_count}`),lt$1._loaded_files.forEach((e=>lt$1.loadedFiles.push(e.url))),lt$1.diagnosticTracing&&ze$1("all assets are loaded in wasm memory"));}(),nl.registerRuntime(it$1),ct$1.mono_wasm_runtime_is_ready||function mono_wasm_runtime_ready(){if(et$1.mono_wasm_runtime_is_ready=ct$1.mono_wasm_runtime_is_ready=!0,vt=0,St={},Ut=-1,globalThis.dotnetDebugger)debugger}();try{e(Ke$1);}catch(e){throw He$1("user callback onRuntimeInitialized() failed",e),e}await async function(){lt$1.diagnosticTracing&&ze$1("mono_wasm_after_user_runtime_initialized");try{if(Ke$1.onDotnetReady)try{await Ke$1.onDotnetReady();}catch(e){throw He$1("onDotnetReady () failed",e),e}}catch(e){throw He$1("mono_wasm_after_user_runtime_initialized () failed",e),e}}(),Pt(t,"mono.onRuntimeInitialized");}catch(e){throw Ke$1.runtimeKeepalivePop(),He$1("onRuntimeInitializedAsync() failed",e),lt$1.mono_exit(1,e),e}ct$1.afterOnRuntimeInitialized.promise_control.resolve();}(u),e.postRun=[()=>async function(e){try{await ct$1.afterOnRuntimeInitialized.promise,lt$1.diagnosticTracing&&ze$1("postRunAsync");const t=Ft();Ke$1.FS_createPath("/","usr",!0,!0),Ke$1.FS_createPath("/","usr/share",!0,!0),e.map((e=>e(Ke$1))),Pt(t,"mono.postRun");}catch(e){throw He$1("postRunAsync() failed",e),lt$1.mono_exit(1,e),e}ct$1.afterPostRun.promise_control.resolve();}(p)],e.ready.then((async()=>{await ct$1.afterPostRun.promise,Pt(t,"mono.emscriptenStartup"),ct$1.dotnetReady.promise_control.resolve(it$1);})).catch((e=>{ct$1.dotnetReady.promise_control.reject(e);})),e.ready=ct$1.dotnetReady.promise;}function Kc(e,t){o$1.mono_wasm_setenv(e,t);}async function el(){ void 0!==lt$1.exitCode&&0!==lt$1.exitCode||await Bc();}async function tl(e){}let nl;function rl(r){const o=Ke$1,a=r,i=globalThis;Object.assign(a.internal,{mono_wasm_exit:e=>{Ke$1.err("early exit "+e);},forceDisposeProxies:Xr,mono_wasm_dump_threads:void 0,logging:void 0,mono_wasm_stringify_as_error_with_stack:Qe$1,mono_wasm_get_loaded_files:js,mono_wasm_send_dbg_command_with_parms:Et,mono_wasm_send_dbg_command:xt,mono_wasm_get_dbg_command_info:It,mono_wasm_get_details:Nt,mono_wasm_release_object:Ct,mono_wasm_call_function_on:Bt,mono_wasm_debugger_resume:At,mono_wasm_detach_debugger:jt,mono_wasm_raise_debug_event:Lt,mono_wasm_change_debugger_log_level:$t,mono_wasm_debugger_attached:Rt,mono_wasm_runtime_is_ready:ct$1.mono_wasm_runtime_is_ready,mono_wasm_get_func_id_to_name_mappings:Ze$1,get_property:pr,set_property:lr,has_property:ur,get_typeof_property:dr,get_global_this:fr,get_dotnet_instance:()=>it$1,dynamic_import:hr,mono_wasm_bind_cs_function:kr,ws_wasm_create:ys,ws_wasm_open:ws,ws_wasm_send:ks,ws_wasm_receive:Ss,ws_wasm_close:vs,ws_wasm_abort:Us,ws_get_state:bs,http_wasm_supports_streaming_request:Lo,http_wasm_supports_streaming_response:Ro,http_wasm_create_controller:Bo,http_wasm_get_response_type:zo,http_wasm_get_response_status:Vo,http_wasm_abort:Oo,http_wasm_transform_stream_write:Co,http_wasm_transform_stream_close:Do,http_wasm_fetch:Mo,http_wasm_fetch_stream:Fo,http_wasm_fetch_bytes:Po,http_wasm_get_response_header_names:Wo,http_wasm_get_response_header_values:Ho,http_wasm_get_response_bytes:Go,http_wasm_get_response_length:qo,http_wasm_get_streamed_response_bytes:Jo,jiterpreter_dump_stats:Lc,jiterpreter_apply_options:ua,jiterpreter_get_options:_a,interp_pgo_load_data:Nc,interp_pgo_save_data:Bc,mono_wasm_gc_lock:ae$1,mono_wasm_gc_unlock:ie$1,monoObjectAsBoolOrNullUnsafe:Pc,monoStringToStringUnsafe:Pe$1,loadLazyAssembly:Dc,loadSatelliteAssemblies:Fc});const c={stringify_as_error_with_stack:Qe$1,instantiate_symbols_asset:As,instantiate_asset:Is,jiterpreter_dump_stats:Lc,forceDisposeProxies:Xr,utf8ToString:Le$1,mono_wasm_process_current_pid:Qc,mono_background_exec:()=>s$1.mono_background_exec(),mono_wasm_ds_exec:()=>s$1.mono_wasm_ds_exec()};Object.assign(ct$1,c);const l={runMain:Wc,runMainAndExit:Vc,exit:lt$1.mono_exit,setEnvironmentVariable:Kc,getAssemblyExports:Ur,setModuleImports:cr,getConfig:()=>ct$1.config,invokeLibraryInitializers:lt$1.invokeLibraryInitializers,setHeapB32:b$1,setHeapB8:y$1,setHeapU8:w$1,setHeapU16:k$1,setHeapU32:S$1,setHeapI8:v$1,setHeapI16:U$1,setHeapI32:T$1,setHeapI52:x$1,setHeapU52:I$1,setHeapI64Big:A$1,setHeapF32:j$1,setHeapF64:$$1,getHeapB32:R$1,getHeapB8:B$1,getHeapU8:N$1,getHeapU16:O$1,getHeapU32:C$1,getHeapI8:M$1,getHeapI16:z$1,getHeapI32:V$1,getHeapI52:W$1,getHeapU52:H$1,getHeapI64Big:q$1,getHeapF32:G$1,getHeapF64:J$1,localHeapViewU8:K$1,localHeapViewU16:ee$1,localHeapViewU32:te$1,localHeapViewI8:X$1,localHeapViewI16:Q$1,localHeapViewI32:Y$1,localHeapViewI64Big:Z$1,localHeapViewF32:ne$1,localHeapViewF64:re$1,collectCpuSamples:null,collectMetrics:null,collectGcDump:null,connectDSRouter:null};return Object.assign(it$1,{INTERNAL:a.internal,Module:o,runtimeBuildInfo:{productVersion:e$1,gitHash:ct$1.gitHash,buildConfiguration:t$1,wasmEnableThreads:n$1,wasmEnableSIMD:true,wasmEnableExceptionHandling:true},...l}),i.getDotnetRuntime?nl=i.getDotnetRuntime.__list:(i.getDotnetRuntime=e=>i.getDotnetRuntime.__list.getRuntime(e),i.getDotnetRuntime.__list=nl=new ol),it$1}class ol{constructor(){this.list={};}registerRuntime(e){return void 0===e.runtimeId&&(e.runtimeId=Object.keys(this.list).length),this.list[e.runtimeId]=wr(e),lt$1.config.runtimeId=e.runtimeId,e.runtimeId}getRuntime(e){const t=this.list[e];return t?t.deref():void 0}}

	var dotnet_runtime_l54crp4aof_js = /*#__PURE__*/Object.freeze({
		__proto__: null,
		configureEmscriptenStartup: Zc,
		configureRuntimeStartup: Yc,
		configureWorkerStartup: tl,
		initializeExports: rl,
		initializeReplacements: jo,
		passEmscriptenInternals: dt$1,
		get runtimeList () { return nl; },
		setRuntimeGlobals: ft$1
	});

	var createDotnetRuntime = (() => {
	  var _scriptDir = new URL("_framework/dotnet.native.x19xkhmd7d.js" + String(__spawnjsBundleUrl).replace(/^[^?#]*/, ''), __spawnjsBundleUrl).href;
	  
	  return (
	async function(moduleArg = {}) {

	// include: shell.js
	// The Module object: Our interface to the outside world. We import
	// and export values on it. There are various ways Module can be used:
	// 1. Not defined. We create it here
	// 2. A function parameter, function(Module) { ..generated code.. }
	// 3. pre-run appended it, var Module = {}; ..generated code..
	// 4. External script tag defines var Module.
	// We need to check if Module already exists (e.g. case 3 above).
	// Substitution will be replaced with actual code on later stage of the build,
	// this way Closure Compiler will not mangle it (e.g. case 4. above).
	// Note that if you want to run closure, and also to use Module
	// after the generated code, you will need to define   var Module = {};
	// before the code. Then that object will be used in the code, and you
	// can continue to use Module afterwards as well.
	var Module = moduleArg;

	// Set up the promise that indicates the Module is initialized
	var readyPromiseResolve, readyPromiseReject;
	Module['ready'] = new Promise((resolve, reject) => {
	  readyPromiseResolve = resolve;
	  readyPromiseReject = reject;
	});

	// --pre-jses are emitted after the Module integration code, so that they can
	// refer to Module (if they choose; they can also define Module)
	// include: /usr/share/dotnet/packs/Microsoft.NETCore.App.Runtime.Mono.browser-wasm/10.0.16/runtimes/browser-wasm/native/src/es6/dotnet.es6.pre.js
	if (_nativeModuleLoaded) throw new Error("Native module already loaded");
	_nativeModuleLoaded = true;
	createDotnetRuntime = Module = moduleArg(Module);
	// end include: /usr/share/dotnet/packs/Microsoft.NETCore.App.Runtime.Mono.browser-wasm/10.0.16/runtimes/browser-wasm/native/src/es6/dotnet.es6.pre.js


	// Sometimes an existing Module object exists with properties
	// meant to overwrite the default module functionality. Here
	// we collect those properties and reapply _after_ we configure
	// the current environment's defaults to avoid having to be so
	// defensive during initialization.
	var moduleOverrides = Object.assign({}, Module);
	var thisProgram = './this.program';
	var quit_ = (status, toThrow) => {
	  throw toThrow;
	};

	// Determine the runtime environment we are in. You can customize this by
	// setting the ENVIRONMENT setting at compile time (see settings.js).

	// Attempt to auto-detect the environment
	var ENVIRONMENT_IS_WEB = typeof window == 'object';
	var ENVIRONMENT_IS_WORKER = typeof importScripts == 'function';
	// N.b. Electron.js environment is simultaneously a NODE-environment, but
	// also a web environment.
	var ENVIRONMENT_IS_NODE = typeof process == 'object' && typeof process.versions == 'object' && typeof process.versions.node == 'string';
	var ENVIRONMENT_IS_SHELL = !ENVIRONMENT_IS_WEB && !ENVIRONMENT_IS_NODE && !ENVIRONMENT_IS_WORKER;

	// `/` should be present at the end if `scriptDirectory` is not empty
	var scriptDirectory = '';
	function locateFile(path) {
	  if (Module['locateFile']) {
	    return Module['locateFile'](path, scriptDirectory);
	  }
	  return scriptDirectory + path;
	}

	// Hooks that are implemented differently in different runtime environments.
	var read_,
	    readAsync,
	    readBinary;

	if (ENVIRONMENT_IS_NODE) {

	  // `require()` is no-op in an ESM module, use `createRequire()` to construct
	  // the require()` function.  This is only necessary for multi-environment
	  // builds, `-sENVIRONMENT=node` emits a static import declaration instead.
	  // TODO: Swap all `require()`'s with `import()`'s?
	  const { createRequire } = await import('module');
	  /** @suppress{duplicate} */
	  var require = createRequire(new URL("_framework/dotnet.native.x19xkhmd7d.js" + String(__spawnjsBundleUrl).replace(/^[^?#]*/, ''), __spawnjsBundleUrl).href);
	  // These modules will usually be used on Node.js. Load them eagerly to avoid
	  // the complexity of lazy-loading.
	  var fs = require('fs');
	  var nodePath = require('path');

	  if (ENVIRONMENT_IS_WORKER) {
	    scriptDirectory = nodePath.dirname(scriptDirectory) + '/';
	  } else {
	    // EXPORT_ES6 + ENVIRONMENT_IS_NODE always requires use of import.meta.url,
	    // since there's no way getting the current absolute path of the module when
	    // support for that is not available.
	    scriptDirectory = require('url').fileURLToPath(new URL('./', new URL("_framework/dotnet.native.x19xkhmd7d.js" + String(__spawnjsBundleUrl).replace(/^[^?#]*/, ''), __spawnjsBundleUrl).href)); // includes trailing slash
	  }

	// include: node_shell_read.js
	read_ = (filename, binary) => {
	  // We need to re-wrap `file://` strings to URLs. Normalizing isn't
	  // necessary in that case, the path should already be absolute.
	  filename = isFileURI(filename) ? new URL(filename) : nodePath.normalize(filename);
	  return fs.readFileSync(filename, binary ? undefined : 'utf8');
	};

	readBinary = (filename) => {
	  var ret = read_(filename, true);
	  if (!ret.buffer) {
	    ret = new Uint8Array(ret);
	  }
	  return ret;
	};

	readAsync = (filename, onload, onerror, binary = true) => {
	  // See the comment in the `read_` function.
	  filename = isFileURI(filename) ? new URL(filename) : nodePath.normalize(filename);
	  fs.readFile(filename, binary ? undefined : 'utf8', (err, data) => {
	    if (err) onerror(err);
	    else onload(binary ? data.buffer : data);
	  });
	};
	// end include: node_shell_read.js
	  if (!Module['thisProgram'] && process.argv.length > 1) {
	    thisProgram = process.argv[1].replace(/\\/g, '/');
	  }

	  process.argv.slice(2);

	  // MODULARIZE will export the module in the proper place outside, we don't need to export here

	  quit_ = (status, toThrow) => {
	    process.exitCode = status;
	    throw toThrow;
	  };

	} else
	if (ENVIRONMENT_IS_SHELL) {

	  if (typeof read != 'undefined') {
	    read_ = read;
	  }

	  readBinary = (f) => {
	    if (typeof readbuffer == 'function') {
	      return new Uint8Array(readbuffer(f));
	    }
	    let data = read(f, 'binary');
	    assert(typeof data == 'object');
	    return data;
	  };

	  readAsync = (f, onload, onerror) => {
	    setTimeout(() => onload(readBinary(f)));
	  };

	  if (typeof clearTimeout == 'undefined') {
	    globalThis.clearTimeout = (id) => {};
	  }

	  if (typeof setTimeout == 'undefined') {
	    // spidermonkey lacks setTimeout but we use it above in readAsync.
	    globalThis.setTimeout = (f) => (typeof f == 'function') ? f() : abort();
	  }

	  if (typeof scriptArgs != 'undefined') {
	    scriptArgs;
	  }

	  if (typeof quit == 'function') {
	    quit_ = (status, toThrow) => {
	      // Unlike node which has process.exitCode, d8 has no such mechanism. So we
	      // have no way to set the exit code and then let the program exit with
	      // that code when it naturally stops running (say, when all setTimeouts
	      // have completed). For that reason, we must call `quit` - the only way to
	      // set the exit code - but quit also halts immediately.  To increase
	      // consistency with node (and the web) we schedule the actual quit call
	      // using a setTimeout to give the current stack and any exception handlers
	      // a chance to run.  This enables features such as addOnPostRun (which
	      // expected to be able to run code after main returns).
	      setTimeout(() => {
	        if (!(toThrow instanceof ExitStatus)) {
	          let toLog = toThrow;
	          if (toThrow && typeof toThrow == 'object' && toThrow.stack) {
	            toLog = [toThrow, toThrow.stack];
	          }
	          err(`exiting due to exception: ${toLog}`);
	        }
	        quit(status);
	      });
	      throw toThrow;
	    };
	  }

	  if (typeof print != 'undefined') {
	    // Prefer to use print/printErr where they exist, as they usually work better.
	    if (typeof console == 'undefined') console = /** @type{!Console} */({});
	    console.log = /** @type{!function(this:Console, ...*): undefined} */ (print);
	    console.warn = console.error = /** @type{!function(this:Console, ...*): undefined} */ (typeof printErr != 'undefined' ? printErr : print);
	  }

	} else

	// Note that this includes Node.js workers when relevant (pthreads is enabled).
	// Node.js workers are detected as a combination of ENVIRONMENT_IS_WORKER and
	// ENVIRONMENT_IS_NODE.
	if (ENVIRONMENT_IS_WEB || ENVIRONMENT_IS_WORKER) {
	  if (ENVIRONMENT_IS_WORKER) { // Check worker, not web, since window could be polyfilled
	    scriptDirectory = self.location.href;
	  } else if (typeof document != 'undefined' && document.currentScript) { // web
	    scriptDirectory = document.currentScript.src;
	  }
	  // When MODULARIZE, this JS may be executed later, after document.currentScript
	  // is gone, so we saved it, and we use it here instead of any other info.
	  if (_scriptDir) {
	    scriptDirectory = _scriptDir;
	  }
	  // blob urls look like blob:http://site.com/etc/etc and we cannot infer anything from them.
	  // otherwise, slice off the final part of the url to find the script directory.
	  // if scriptDirectory does not contain a slash, lastIndexOf will return -1,
	  // and scriptDirectory will correctly be replaced with an empty string.
	  // If scriptDirectory contains a query (starting with ?) or a fragment (starting with #),
	  // they are removed because they could contain a slash.
	  if (scriptDirectory.startsWith('blob:')) {
	    scriptDirectory = '';
	  } else {
	    scriptDirectory = scriptDirectory.substr(0, scriptDirectory.replace(/[?#].*/, '').lastIndexOf('/')+1);
	  }

	  // Differentiate the Web Worker from the Node Worker case, as reading must
	  // be done differently.
	  {
	// include: web_or_worker_shell_read.js
	read_ = (url) => {
	    var xhr = new XMLHttpRequest();
	    xhr.open('GET', url, false);
	    xhr.send(null);
	    return xhr.responseText;
	  };

	  if (ENVIRONMENT_IS_WORKER) {
	    readBinary = (url) => {
	      var xhr = new XMLHttpRequest();
	      xhr.open('GET', url, false);
	      xhr.responseType = 'arraybuffer';
	      xhr.send(null);
	      return new Uint8Array(/** @type{!ArrayBuffer} */(xhr.response));
	    };
	  }

	  readAsync = (url, onload, onerror) => {
	    var xhr = new XMLHttpRequest();
	    xhr.open('GET', url, true);
	    xhr.responseType = 'arraybuffer';
	    xhr.onload = () => {
	      if (xhr.status == 200 || (xhr.status == 0 && xhr.response)) { // file URLs can return 0
	        onload(xhr.response);
	        return;
	      }
	      onerror();
	    };
	    xhr.onerror = onerror;
	    xhr.send(null);
	  };

	// end include: web_or_worker_shell_read.js
	  }
	} else
	;

	var out = Module['print'] || console.log.bind(console);
	var err = Module['printErr'] || console.error.bind(console);

	// Merge back in the overrides
	Object.assign(Module, moduleOverrides);
	// Free the object hierarchy contained in the overrides, this lets the GC
	// reclaim data used.
	moduleOverrides = null;

	// Emit code to handle expected values on the Module object. This applies Module.x
	// to the proper local x. This has two benefits: first, we only emit it if it is
	// expected to arrive, and second, by using a local everywhere else that can be
	// minified.

	if (Module['arguments']) Module['arguments'];

	if (Module['thisProgram']) thisProgram = Module['thisProgram'];

	if (Module['quit']) quit_ = Module['quit'];

	// perform assertions in shell.js after we set up out() and err(), as otherwise if an assertion fails it cannot print the message
	// end include: shell.js

	// include: preamble.js
	// === Preamble library stuff ===

	// Documentation for the public APIs defined in this file must be updated in:
	//    site/source/docs/api_reference/preamble.js.rst
	// A prebuilt local version of the documentation is available at:
	//    site/build/text/docs/api_reference/preamble.js.txt
	// You can also build docs locally as HTML or other formats in site/
	// An online HTML version (which may be of a different version of Emscripten)
	//    is up at http://kripken.github.io/emscripten-site/docs/api_reference/preamble.js.html

	var wasmBinary; 
	if (Module['wasmBinary']) wasmBinary = Module['wasmBinary'];

	// include: base64Utils.js
	// include: polyfill/atob.js
	// Copied from https://github.com/strophe/strophejs/blob/e06d027/src/polyfills.js#L149

	// This code was written by Tyler Akins and has been placed in the
	// public domain.  It would be nice if you left this header intact.
	// Base64 code from Tyler Akins -- http://rumkin.com

	if (typeof atob == 'undefined') {
	  if (typeof global != 'undefined' && typeof globalThis == 'undefined') {
	    globalThis = global;
	  }

	  /**
	   * Decodes a base64 string.
	   * @param {string} input The string to decode.
	   */
	  globalThis.atob = function(input) {
	    var keyStr = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/=';

	    var output = '';
	    var chr1, chr2, chr3;
	    var enc1, enc2, enc3, enc4;
	    var i = 0;
	    // remove all characters that are not A-Z, a-z, 0-9, +, /, or =
	    input = input.replace(/[^A-Za-z0-9\+\/\=]/g, '');
	    do {
	      enc1 = keyStr.indexOf(input.charAt(i++));
	      enc2 = keyStr.indexOf(input.charAt(i++));
	      enc3 = keyStr.indexOf(input.charAt(i++));
	      enc4 = keyStr.indexOf(input.charAt(i++));

	      chr1 = (enc1 << 2) | (enc2 >> 4);
	      chr2 = ((enc2 & 15) << 4) | (enc3 >> 2);
	      chr3 = ((enc3 & 3) << 6) | enc4;

	      output = output + String.fromCharCode(chr1);

	      if (enc3 !== 64) {
	        output = output + String.fromCharCode(chr2);
	      }
	      if (enc4 !== 64) {
	        output = output + String.fromCharCode(chr3);
	      }
	    } while (i < input.length);
	    return output;
	  };
	}
	// end include: base64Utils.js
	// Wasm globals

	var wasmMemory;

	//========================================
	// Runtime essentials
	//========================================

	// whether we are quitting the application. no code should run after this.
	// set in exit() and abort()
	var ABORT = false;

	// set by exit() and abort().  Passed to 'onExit' handler.
	// NOTE: This is also used as the process return code code in shell environments
	// but only when noExitRuntime is false.
	var EXITSTATUS;

	// In STRICT mode, we only define assert() when ASSERTIONS is set.  i.e. we
	// don't define it at all in release modes.  This matches the behaviour of
	// MINIMAL_RUNTIME.
	// TODO(sbc): Make this the default even without STRICT enabled.
	/** @type {function(*, string=)} */
	function assert(condition, text) {
	  if (!condition) {
	    // This build was created without ASSERTIONS defined.  `assert()` should not
	    // ever be called in this configuration but in case there are callers in
	    // the wild leave this simple abort() implementation here for now.
	    abort(text);
	  }
	}

	// Memory management

	var /** @type {!Int8Array} */
	  HEAP8,
	/** @type {!Uint8Array} */
	  HEAPU8,
	/** @type {!Int16Array} */
	  HEAP16,
	/** @type {!Uint16Array} */
	  HEAPU16,
	/** @type {!Int32Array} */
	  HEAP32,
	/** @type {!Uint32Array} */
	  HEAPU32,
	/** @type {!Float32Array} */
	  HEAPF32,
	/* BigInt64Array type is not correctly defined in closure
	/** not-@type {!BigInt64Array} */
	  HEAP64,
	/** @type {!Float64Array} */
	  HEAPF64;

	// include: runtime_shared.js
	function updateMemoryViews() {
	  var b = wasmMemory.buffer;
	  Module['HEAP8'] = HEAP8 = new Int8Array(b);
	  Module['HEAP16'] = HEAP16 = new Int16Array(b);
	  Module['HEAPU8'] = HEAPU8 = new Uint8Array(b);
	  Module['HEAPU16'] = HEAPU16 = new Uint16Array(b);
	  Module['HEAP32'] = HEAP32 = new Int32Array(b);
	  Module['HEAPU32'] = HEAPU32 = new Uint32Array(b);
	  Module['HEAPF32'] = HEAPF32 = new Float32Array(b);
	  Module['HEAPF64'] = HEAPF64 = new Float64Array(b);
	  Module['HEAP64'] = HEAP64 = new BigInt64Array(b);
	  Module['HEAPU64'] = new BigUint64Array(b);
	}
	// end include: runtime_shared.js
	// include: runtime_stack_check.js
	// end include: runtime_stack_check.js
	// include: runtime_assertions.js
	// end include: runtime_assertions.js
	var __ATPRERUN__  = []; // functions called before the runtime is initialized
	var __ATINIT__    = []; // functions called during startup
	var __ATEXIT__    = []; // functions called during shutdown
	var __ATPOSTRUN__ = []; // functions called after the main() is called

	var runtimeInitialized = false;

	var runtimeExited = false;

	function preRun() {
	  if (Module['preRun']) {
	    if (typeof Module['preRun'] == 'function') Module['preRun'] = [Module['preRun']];
	    while (Module['preRun'].length) {
	      addOnPreRun(Module['preRun'].shift());
	    }
	  }
	  callRuntimeCallbacks(__ATPRERUN__);
	}

	function initRuntime() {
	  runtimeInitialized = true;

	  
	if (!Module['noFSInit'] && !FS.init.initialized)
	  FS.init();
	FS.ignorePermissions = false;
	SOCKFS.root = FS.mount(SOCKFS, {}, null);
	  callRuntimeCallbacks(__ATINIT__);
	}

	function exitRuntime() {
	  ___funcs_on_exit(); // Native atexit() functions
	  callRuntimeCallbacks(__ATEXIT__);
	  FS.quit();
	  runtimeExited = true;
	}

	function postRun() {

	  if (Module['postRun']) {
	    if (typeof Module['postRun'] == 'function') Module['postRun'] = [Module['postRun']];
	    while (Module['postRun'].length) {
	      addOnPostRun(Module['postRun'].shift());
	    }
	  }

	  callRuntimeCallbacks(__ATPOSTRUN__);
	}

	function addOnPreRun(cb) {
	  __ATPRERUN__.unshift(cb);
	}

	function addOnInit(cb) {
	  __ATINIT__.unshift(cb);
	}

	function addOnPostRun(cb) {
	  __ATPOSTRUN__.unshift(cb);
	}

	// include: runtime_math.js
	// https://developer.mozilla.org/en-US/docs/Web/JavaScript/Reference/Global_Objects/Math/imul

	// https://developer.mozilla.org/en-US/docs/Web/JavaScript/Reference/Global_Objects/Math/fround

	// https://developer.mozilla.org/en-US/docs/Web/JavaScript/Reference/Global_Objects/Math/clz32

	// https://developer.mozilla.org/en-US/docs/Web/JavaScript/Reference/Global_Objects/Math/trunc

	// end include: runtime_math.js
	// A counter of dependencies for calling run(). If we need to
	// do asynchronous work before running, increment this and
	// decrement it. Incrementing must happen in a place like
	// Module.preRun (used by emcc to add file preloading).
	// Note that you can add dependencies in preRun, even though
	// it happens right before run - run will be postponed until
	// the dependencies are met.
	var runDependencies = 0;
	var dependenciesFulfilled = null; // overridden to take different actions when all run dependencies are fulfilled

	function getUniqueRunDependency(id) {
	  return id;
	}

	function addRunDependency(id) {
	  runDependencies++;

	  Module['monitorRunDependencies']?.(runDependencies);

	}

	function removeRunDependency(id) {
	  runDependencies--;

	  Module['monitorRunDependencies']?.(runDependencies);

	  if (runDependencies == 0) {
	    if (dependenciesFulfilled) {
	      var callback = dependenciesFulfilled;
	      dependenciesFulfilled = null;
	      callback(); // can add another dependenciesFulfilled
	    }
	  }
	}

	/** @param {string|number=} what */
	function abort(what) {
	  Module['onAbort']?.(what);

	  what = 'Aborted(' + what + ')';
	  // TODO(sbc): Should we remove printing and leave it up to whoever
	  // catches the exception?
	  err(what);

	  ABORT = true;
	  EXITSTATUS = 1;

	  what += '. Build with -sASSERTIONS for more info.';

	  // Use a wasm runtime error, because a JS error might be seen as a foreign
	  // exception, which means we'd run destructors on it. We need the error to
	  // simply make the program stop.
	  // FIXME This approach does not work in Wasm EH because it currently does not assume
	  // all RuntimeErrors are from traps; it decides whether a RuntimeError is from
	  // a trap or not based on a hidden field within the object. So at the moment
	  // we don't have a way of throwing a wasm trap from JS. TODO Make a JS API that
	  // allows this in the wasm spec.

	  // Suppress closure compiler warning here. Closure compiler's builtin extern
	  // definition for WebAssembly.RuntimeError claims it takes no arguments even
	  // though it can.
	  // TODO(https://github.com/google/closure-compiler/pull/3913): Remove if/when upstream closure gets fixed.
	  // See above, in the meantime, we resort to wasm code for trapping.
	  //
	  // In case abort() is called before the module is initialized, wasmExports
	  // and its exported '__trap' function is not available, in which case we throw
	  // a RuntimeError.
	  //
	  // We trap instead of throwing RuntimeError to prevent infinite-looping in
	  // Wasm EH code (because RuntimeError is considered as a foreign exception and
	  // caught by 'catch_all'), but in case throwing RuntimeError is fine because
	  // the module has not even been instantiated, even less running.
	  if (runtimeInitialized) {
	    ___trap();
	  }
	  /** @suppress {checkTypes} */
	  var e = new WebAssembly.RuntimeError(what);

	  readyPromiseReject(e);
	  // Throw the error whether or not MODULARIZE is set because abort is used
	  // in code paths apart from instantiation where an exception is expected
	  // to be thrown when abort is called.
	  throw e;
	}

	// include: memoryprofiler.js
	// end include: memoryprofiler.js
	// include: URIUtils.js
	// Prefix of data URIs emitted by SINGLE_FILE and related options.
	var dataURIPrefix = 'data:application/octet-stream;base64,';

	/**
	 * Indicates whether filename is a base64 data URI.
	 * @noinline
	 */
	var isDataURI = (filename) => filename.startsWith(dataURIPrefix);

	/**
	 * Indicates whether filename is delivered via file protocol (as opposed to http/https)
	 * @noinline
	 */
	var isFileURI = (filename) => filename.startsWith('file://');
	// end include: URIUtils.js
	// include: runtime_exceptions.js
	// end include: runtime_exceptions.js
	var wasmBinaryFile;
	if (Module['locateFile']) {
	  wasmBinaryFile = 'dotnet.native.wasm';
	  if (!isDataURI(wasmBinaryFile)) {
	    wasmBinaryFile = locateFile(wasmBinaryFile);
	  }
	} else {
	  if (ENVIRONMENT_IS_SHELL)
	    wasmBinaryFile = 'dotnet.native.wasm';
	  else
	  // Use bundler-friendly `new URL(..., import.meta.url)` pattern; works in browsers too.
	  wasmBinaryFile = new URL('dotnet.native.wasm', new URL("_framework/dotnet.native.x19xkhmd7d.js" + String(__spawnjsBundleUrl).replace(/^[^?#]*/, ''), __spawnjsBundleUrl).href).href;
	}

	function getBinarySync(file) {
	  if (file == wasmBinaryFile && wasmBinary) {
	    return new Uint8Array(wasmBinary);
	  }
	  if (readBinary) {
	    return readBinary(file);
	  }
	  throw 'both async and sync fetching of the wasm failed';
	}

	function getBinaryPromise(binaryFile) {
	  // If we don't have the binary yet, try to load it asynchronously.
	  // Fetch has some additional restrictions over XHR, like it can't be used on a file:// url.
	  // See https://github.com/github/fetch/pull/92#issuecomment-140665932
	  // Cordova or Electron apps are typically loaded from a file:// url.
	  // So use fetch if it is available and the url is not a file, otherwise fall back to XHR.
	  if (!wasmBinary
	      && (ENVIRONMENT_IS_WEB || ENVIRONMENT_IS_WORKER)) {
	    if (typeof fetch$1 == 'function'
	      && !isFileURI(binaryFile)
	    ) {
	      return fetch$1(binaryFile, { credentials: 'same-origin' }).then((response) => {
	        if (!response['ok']) {
	          throw `failed to load wasm binary file at '${binaryFile}'`;
	        }
	        return response['arrayBuffer']();
	      }).catch(() => getBinarySync(binaryFile));
	    }
	    else if (readAsync) {
	      // fetch is not available or url is file => try XHR (readAsync uses XHR internally)
	      return new Promise((resolve, reject) => {
	        readAsync(binaryFile, (response) => resolve(new Uint8Array(/** @type{!ArrayBuffer} */(response))), reject);
	      });
	    }
	  }

	  // Otherwise, getBinarySync should be able to get it synchronously
	  return Promise.resolve().then(() => getBinarySync(binaryFile));
	}

	function instantiateArrayBuffer(binaryFile, imports, receiver) {
	  return getBinaryPromise(binaryFile).then((binary) => {
	    return WebAssembly.instantiate(binary, imports);
	  }).then(receiver, (reason) => {
	    err(`failed to asynchronously prepare wasm: ${reason}`);

	    abort(reason);
	  });
	}

	function instantiateAsync(binary, binaryFile, imports, callback) {
	  if (!binary &&
	      typeof WebAssembly.instantiateStreaming == 'function' &&
	      !isDataURI(binaryFile) &&
	      // Don't use streaming for file:// delivered objects in a webview, fetch them synchronously.
	      !isFileURI(binaryFile) &&
	      // Avoid instantiateStreaming() on Node.js environment for now, as while
	      // Node.js v18.1.0 implements it, it does not have a full fetch()
	      // implementation yet.
	      //
	      // Reference:
	      //   https://github.com/emscripten-core/emscripten/pull/16917
	      !ENVIRONMENT_IS_NODE &&
	      typeof fetch$1 == 'function') {
	    return fetch$1(binaryFile, { credentials: 'same-origin' }).then((response) => {
	      // Suppress closure warning here since the upstream definition for
	      // instantiateStreaming only allows Promise<Repsponse> rather than
	      // an actual Response.
	      // TODO(https://github.com/google/closure-compiler/pull/3913): Remove if/when upstream closure is fixed.
	      /** @suppress {checkTypes} */
	      var result = WebAssembly.instantiateStreaming(response, imports);

	      return result.then(
	        callback,
	        function(reason) {
	          // We expect the most common failure cause to be a bad MIME type for the binary,
	          // in which case falling back to ArrayBuffer instantiation should work.
	          err(`wasm streaming compile failed: ${reason}`);
	          err('falling back to ArrayBuffer instantiation');
	          return instantiateArrayBuffer(binaryFile, imports, callback);
	        });
	    });
	  }
	  return instantiateArrayBuffer(binaryFile, imports, callback);
	}

	// Create the wasm instance.
	// Receives the wasm imports, returns the exports.
	function createWasm() {
	  // prepare imports
	  var info = {
	    'env': wasmImports,
	    'wasi_snapshot_preview1': wasmImports,
	  };
	  // Load the wasm module and create an instance of using native support in the JS engine.
	  // handle a generated wasm instance, receiving its exports and
	  // performing other necessary setup
	  /** @param {WebAssembly.Module=} module*/
	  function receiveInstance(instance, module) {
	    wasmExports = instance.exports;

	    Module['wasmExports'] = wasmExports;

	    wasmMemory = wasmExports['memory'];
	    
	    updateMemoryViews();

	    wasmTable = wasmExports['__indirect_function_table'];
	    

	    addOnInit(wasmExports['__wasm_call_ctors']);

	    removeRunDependency();
	    return wasmExports;
	  }
	  // wait for the pthread pool (if any)
	  addRunDependency();

	  // Prefer streaming instantiation if available.
	  function receiveInstantiationResult(result) {
	    // 'result' is a ResultObject object which has both the module and instance.
	    // receiveInstance() will swap in the exports (to Module.asm) so they can be called
	    // TODO: Due to Closure regression https://github.com/google/closure-compiler/issues/3193, the above line no longer optimizes out down to the following line.
	    // When the regression is fixed, can restore the above PTHREADS-enabled path.
	    receiveInstance(result['instance']);
	  }

	  // User shell pages can write their own Module.instantiateWasm = function(imports, successCallback) callback
	  // to manually instantiate the Wasm module themselves. This allows pages to
	  // run the instantiation parallel to any other async startup actions they are
	  // performing.
	  // Also pthreads and wasm workers initialize the wasm instance through this
	  // path.
	  if (Module['instantiateWasm']) {

	    try {
	      return Module['instantiateWasm'](info, receiveInstance);
	    } catch(e) {
	      err(`Module.instantiateWasm callback failed with error: ${e}`);
	        // If instantiation fails, reject the module ready promise.
	        readyPromiseReject(e);
	    }
	  }

	  // If instantiation fails, reject the module ready promise.
	  instantiateAsync(wasmBinary, wasmBinaryFile, info, receiveInstantiationResult).catch(readyPromiseReject);
	  return {}; // no exports yet; we'll fill them in later
	}

	// include: runtime_debug.js
	// end include: runtime_debug.js
	// === Body ===
	// end include: preamble.js


	  /** @constructor */
	  function ExitStatus(status) {
	      this.name = 'ExitStatus';
	      this.message = `Program terminated with exit(${status})`;
	      this.status = status;
	    }

	  var callRuntimeCallbacks = (callbacks) => {
	      while (callbacks.length > 0) {
	        // Pass the module as the first argument.
	        callbacks.shift()(Module);
	      }
	    };

	  
	    /**
	     * @param {number} ptr
	     * @param {string} type
	     */
	  function getValue(ptr, type = 'i8') {
	    if (type.endsWith('*')) type = '*';
	    switch (type) {
	      case 'i1': return HEAP8[ptr];
	      case 'i8': return HEAP8[ptr];
	      case 'i16': return HEAP16[((ptr)>>1)];
	      case 'i32': return HEAP32[((ptr)>>2)];
	      case 'i64': return HEAP64[((ptr)>>3)];
	      case 'float': return HEAPF32[((ptr)>>2)];
	      case 'double': return HEAPF64[((ptr)>>3)];
	      case '*': return HEAPU32[((ptr)>>2)];
	      default: abort(`invalid type for getValue: ${type}`);
	    }
	  }

	  var noExitRuntime = Module['noExitRuntime'] || false;

	  
	    /**
	     * @param {number} ptr
	     * @param {number} value
	     * @param {string} type
	     */
	  function setValue(ptr, value, type = 'i8') {
	    if (type.endsWith('*')) type = '*';
	    switch (type) {
	      case 'i1': HEAP8[ptr] = value; break;
	      case 'i8': HEAP8[ptr] = value; break;
	      case 'i16': HEAP16[((ptr)>>1)] = value; break;
	      case 'i32': HEAP32[((ptr)>>2)] = value; break;
	      case 'i64': HEAP64[((ptr)>>3)] = BigInt(value); break;
	      case 'float': HEAPF32[((ptr)>>2)] = value; break;
	      case 'double': HEAPF64[((ptr)>>3)] = value; break;
	      case '*': HEAPU32[((ptr)>>2)] = value; break;
	      default: abort(`invalid type for setValue: ${type}`);
	    }
	  }

	  var UTF8Decoder = typeof TextDecoder != 'undefined' ? new TextDecoder('utf8') : undefined;
	  
	    /**
	     * Given a pointer 'idx' to a null-terminated UTF8-encoded string in the given
	     * array that contains uint8 values, returns a copy of that string as a
	     * Javascript String object.
	     * heapOrArray is either a regular array, or a JavaScript typed array view.
	     * @param {number} idx
	     * @param {number=} maxBytesToRead
	     * @return {string}
	     */
	  var UTF8ArrayToString = (heapOrArray, idx, maxBytesToRead) => {
	      var endIdx = idx + maxBytesToRead;
	      var endPtr = idx;
	      // TextDecoder needs to know the byte length in advance, it doesn't stop on
	      // null terminator by itself.  Also, use the length info to avoid running tiny
	      // strings through TextDecoder, since .subarray() allocates garbage.
	      // (As a tiny code save trick, compare endPtr against endIdx using a negation,
	      // so that undefined means Infinity)
	      while (heapOrArray[endPtr] && !(endPtr >= endIdx)) ++endPtr;
	  
	      if (endPtr - idx > 16 && heapOrArray.buffer && UTF8Decoder) {
	        return UTF8Decoder.decode(heapOrArray.subarray(idx, endPtr));
	      }
	      var str = '';
	      // If building with TextDecoder, we have already computed the string length
	      // above, so test loop end condition against that
	      while (idx < endPtr) {
	        // For UTF8 byte structure, see:
	        // http://en.wikipedia.org/wiki/UTF-8#Description
	        // https://www.ietf.org/rfc/rfc2279.txt
	        // https://tools.ietf.org/html/rfc3629
	        var u0 = heapOrArray[idx++];
	        if (!(u0 & 0x80)) { str += String.fromCharCode(u0); continue; }
	        var u1 = heapOrArray[idx++] & 63;
	        if ((u0 & 0xE0) == 0xC0) { str += String.fromCharCode(((u0 & 31) << 6) | u1); continue; }
	        var u2 = heapOrArray[idx++] & 63;
	        if ((u0 & 0xF0) == 0xE0) {
	          u0 = ((u0 & 15) << 12) | (u1 << 6) | u2;
	        } else {
	          u0 = ((u0 & 7) << 18) | (u1 << 12) | (u2 << 6) | (heapOrArray[idx++] & 63);
	        }
	  
	        if (u0 < 0x10000) {
	          str += String.fromCharCode(u0);
	        } else {
	          var ch = u0 - 0x10000;
	          str += String.fromCharCode(0xD800 | (ch >> 10), 0xDC00 | (ch & 0x3FF));
	        }
	      }
	      return str;
	    };
	  
	    /**
	     * Given a pointer 'ptr' to a null-terminated UTF8-encoded string in the
	     * emscripten HEAP, returns a copy of that string as a Javascript String object.
	     *
	     * @param {number} ptr
	     * @param {number=} maxBytesToRead - An optional length that specifies the
	     *   maximum number of bytes to read. You can omit this parameter to scan the
	     *   string until the first 0 byte. If maxBytesToRead is passed, and the string
	     *   at [ptr, ptr+maxBytesToReadr[ contains a null byte in the middle, then the
	     *   string will cut short at that byte index (i.e. maxBytesToRead will not
	     *   produce a string of exact length [ptr, ptr+maxBytesToRead[) N.B. mixing
	     *   frequent uses of UTF8ToString() with and without maxBytesToRead may throw
	     *   JS JIT optimizations off, so it is worth to consider consistently using one
	     * @return {string}
	     */
	  var UTF8ToString = (ptr, maxBytesToRead) => {
	      return ptr ? UTF8ArrayToString(HEAPU8, ptr, maxBytesToRead) : '';
	    };
	  var ___assert_fail = (condition, filename, line, func) => {
	      abort(`Assertion failed: ${UTF8ToString(condition)}, at: ` + [filename ? UTF8ToString(filename) : 'unknown filename', line, func ? UTF8ToString(func) : 'unknown function']);
	    };

	  var PATH = {
	  isAbs:(path) => path.charAt(0) === '/',
	  splitPath:(filename) => {
	        var splitPathRe = /^(\/?|)([\s\S]*?)((?:\.{1,2}|[^\/]+?|)(\.[^.\/]*|))(?:[\/]*)$/;
	        return splitPathRe.exec(filename).slice(1);
	      },
	  normalizeArray:(parts, allowAboveRoot) => {
	        // if the path tries to go above the root, `up` ends up > 0
	        var up = 0;
	        for (var i = parts.length - 1; i >= 0; i--) {
	          var last = parts[i];
	          if (last === '.') {
	            parts.splice(i, 1);
	          } else if (last === '..') {
	            parts.splice(i, 1);
	            up++;
	          } else if (up) {
	            parts.splice(i, 1);
	            up--;
	          }
	        }
	        // if the path is allowed to go above the root, restore leading ..s
	        if (allowAboveRoot) {
	          for (; up; up--) {
	            parts.unshift('..');
	          }
	        }
	        return parts;
	      },
	  normalize:(path) => {
	        var isAbsolute = PATH.isAbs(path),
	            trailingSlash = path.substr(-1) === '/';
	        // Normalize the path
	        path = PATH.normalizeArray(path.split('/').filter((p) => !!p), !isAbsolute).join('/');
	        if (!path && !isAbsolute) {
	          path = '.';
	        }
	        if (path && trailingSlash) {
	          path += '/';
	        }
	        return (isAbsolute ? '/' : '') + path;
	      },
	  dirname:(path) => {
	        var result = PATH.splitPath(path),
	            root = result[0],
	            dir = result[1];
	        if (!root && !dir) {
	          // No dirname whatsoever
	          return '.';
	        }
	        if (dir) {
	          // It has a dirname, strip trailing slash
	          dir = dir.substr(0, dir.length - 1);
	        }
	        return root + dir;
	      },
	  basename:(path) => {
	        // EMSCRIPTEN return '/'' for '/', not an empty string
	        if (path === '/') return '/';
	        path = PATH.normalize(path);
	        path = path.replace(/\/$/, "");
	        var lastSlash = path.lastIndexOf('/');
	        if (lastSlash === -1) return path;
	        return path.substr(lastSlash+1);
	      },
	  join:(...paths) => PATH.normalize(paths.join('/')),
	  join2:(l, r) => PATH.normalize(l + '/' + r),
	  };
	  
	  var initRandomFill = () => {
	      if (typeof crypto == 'object' && typeof crypto['getRandomValues'] == 'function') {
	        // for modern web browsers
	        return (view) => crypto.getRandomValues(view);
	      } else
	      if (ENVIRONMENT_IS_NODE) {
	        // for nodejs with or without crypto support included
	        try {
	          var crypto_module = require('crypto');
	          var randomFillSync = crypto_module['randomFillSync'];
	          if (randomFillSync) {
	            // nodejs with LTS crypto support
	            return (view) => crypto_module['randomFillSync'](view);
	          }
	          // very old nodejs with the original crypto API
	          var randomBytes = crypto_module['randomBytes'];
	          return (view) => (
	            view.set(randomBytes(view.byteLength)),
	            // Return the original view to match modern native implementations.
	            view
	          );
	        } catch (e) {
	          // nodejs doesn't have crypto support
	        }
	      }
	      // we couldn't find a proper implementation, as Math.random() is not suitable for /dev/random, see emscripten-core/emscripten/pull/7096
	      abort('initRandomDevice');
	    };
	  var randomFill = (view) => {
	      // Lazily init on the first invocation.
	      return (randomFill = initRandomFill())(view);
	    };
	  
	  
	  
	  var PATH_FS = {
	  resolve:(...args) => {
	        var resolvedPath = '',
	          resolvedAbsolute = false;
	        for (var i = args.length - 1; i >= -1 && !resolvedAbsolute; i--) {
	          var path = (i >= 0) ? args[i] : FS.cwd();
	          // Skip empty and invalid entries
	          if (typeof path != 'string') {
	            throw new TypeError('Arguments to path.resolve must be strings');
	          } else if (!path) {
	            return ''; // an invalid portion invalidates the whole thing
	          }
	          resolvedPath = path + '/' + resolvedPath;
	          resolvedAbsolute = PATH.isAbs(path);
	        }
	        // At this point the path should be resolved to a full absolute path, but
	        // handle relative paths to be safe (might happen when process.cwd() fails)
	        resolvedPath = PATH.normalizeArray(resolvedPath.split('/').filter((p) => !!p), !resolvedAbsolute).join('/');
	        return ((resolvedAbsolute ? '/' : '') + resolvedPath) || '.';
	      },
	  relative:(from, to) => {
	        from = PATH_FS.resolve(from).substr(1);
	        to = PATH_FS.resolve(to).substr(1);
	        function trim(arr) {
	          var start = 0;
	          for (; start < arr.length; start++) {
	            if (arr[start] !== '') break;
	          }
	          var end = arr.length - 1;
	          for (; end >= 0; end--) {
	            if (arr[end] !== '') break;
	          }
	          if (start > end) return [];
	          return arr.slice(start, end - start + 1);
	        }
	        var fromParts = trim(from.split('/'));
	        var toParts = trim(to.split('/'));
	        var length = Math.min(fromParts.length, toParts.length);
	        var samePartsLength = length;
	        for (var i = 0; i < length; i++) {
	          if (fromParts[i] !== toParts[i]) {
	            samePartsLength = i;
	            break;
	          }
	        }
	        var outputParts = [];
	        for (var i = samePartsLength; i < fromParts.length; i++) {
	          outputParts.push('..');
	        }
	        outputParts = outputParts.concat(toParts.slice(samePartsLength));
	        return outputParts.join('/');
	      },
	  };
	  
	  
	  
	  var FS_stdin_getChar_buffer = [];
	  
	  var lengthBytesUTF8 = (str) => {
	      var len = 0;
	      for (var i = 0; i < str.length; ++i) {
	        // Gotcha: charCodeAt returns a 16-bit word that is a UTF-16 encoded code
	        // unit, not a Unicode code point of the character! So decode
	        // UTF16->UTF32->UTF8.
	        // See http://unicode.org/faq/utf_bom.html#utf16-3
	        var c = str.charCodeAt(i); // possibly a lead surrogate
	        if (c <= 0x7F) {
	          len++;
	        } else if (c <= 0x7FF) {
	          len += 2;
	        } else if (c >= 0xD800 && c <= 0xDFFF) {
	          len += 4; ++i;
	        } else {
	          len += 3;
	        }
	      }
	      return len;
	    };
	  
	  var stringToUTF8Array = (str, heap, outIdx, maxBytesToWrite) => {
	      // Parameter maxBytesToWrite is not optional. Negative values, 0, null,
	      // undefined and false each don't write out any bytes.
	      if (!(maxBytesToWrite > 0))
	        return 0;
	  
	      var startIdx = outIdx;
	      var endIdx = outIdx + maxBytesToWrite - 1; // -1 for string null terminator.
	      for (var i = 0; i < str.length; ++i) {
	        // Gotcha: charCodeAt returns a 16-bit word that is a UTF-16 encoded code
	        // unit, not a Unicode code point of the character! So decode
	        // UTF16->UTF32->UTF8.
	        // See http://unicode.org/faq/utf_bom.html#utf16-3
	        // For UTF8 byte structure, see http://en.wikipedia.org/wiki/UTF-8#Description
	        // and https://www.ietf.org/rfc/rfc2279.txt
	        // and https://tools.ietf.org/html/rfc3629
	        var u = str.charCodeAt(i); // possibly a lead surrogate
	        if (u >= 0xD800 && u <= 0xDFFF) {
	          var u1 = str.charCodeAt(++i);
	          u = 0x10000 + ((u & 0x3FF) << 10) | (u1 & 0x3FF);
	        }
	        if (u <= 0x7F) {
	          if (outIdx >= endIdx) break;
	          heap[outIdx++] = u;
	        } else if (u <= 0x7FF) {
	          if (outIdx + 1 >= endIdx) break;
	          heap[outIdx++] = 0xC0 | (u >> 6);
	          heap[outIdx++] = 0x80 | (u & 63);
	        } else if (u <= 0xFFFF) {
	          if (outIdx + 2 >= endIdx) break;
	          heap[outIdx++] = 0xE0 | (u >> 12);
	          heap[outIdx++] = 0x80 | ((u >> 6) & 63);
	          heap[outIdx++] = 0x80 | (u & 63);
	        } else {
	          if (outIdx + 3 >= endIdx) break;
	          heap[outIdx++] = 0xF0 | (u >> 18);
	          heap[outIdx++] = 0x80 | ((u >> 12) & 63);
	          heap[outIdx++] = 0x80 | ((u >> 6) & 63);
	          heap[outIdx++] = 0x80 | (u & 63);
	        }
	      }
	      // Null-terminate the pointer to the buffer.
	      heap[outIdx] = 0;
	      return outIdx - startIdx;
	    };
	  /** @type {function(string, boolean=, number=)} */
	  function intArrayFromString(stringy, dontAddNull, length) {
	    var len = lengthBytesUTF8(stringy)+1;
	    var u8array = new Array(len);
	    var numBytesWritten = stringToUTF8Array(stringy, u8array, 0, u8array.length);
	    if (dontAddNull) u8array.length = numBytesWritten;
	    return u8array;
	  }
	  var FS_stdin_getChar = () => {
	      if (!FS_stdin_getChar_buffer.length) {
	        var result = null;
	        if (ENVIRONMENT_IS_NODE) {
	          // we will read data by chunks of BUFSIZE
	          var BUFSIZE = 256;
	          var buf = Buffer.alloc(BUFSIZE);
	          var bytesRead = 0;
	  
	          // For some reason we must suppress a closure warning here, even though
	          // fd definitely exists on process.stdin, and is even the proper way to
	          // get the fd of stdin,
	          // https://github.com/nodejs/help/issues/2136#issuecomment-523649904
	          // This started to happen after moving this logic out of library_tty.js,
	          // so it is related to the surrounding code in some unclear manner.
	          /** @suppress {missingProperties} */
	          var fd = process.stdin.fd;
	  
	          try {
	            bytesRead = fs.readSync(fd, buf);
	          } catch(e) {
	            // Cross-platform differences: on Windows, reading EOF throws an exception, but on other OSes,
	            // reading EOF returns 0. Uniformize behavior by treating the EOF exception to return 0.
	            if (e.toString().includes('EOF')) bytesRead = 0;
	            else throw e;
	          }
	  
	          if (bytesRead > 0) {
	            result = buf.slice(0, bytesRead).toString('utf-8');
	          } else {
	            result = null;
	          }
	        } else
	        if (typeof window != 'undefined' &&
	          typeof window.prompt == 'function') {
	          // Browser.
	          result = window.prompt('Input: ');  // returns null on cancel
	          if (result !== null) {
	            result += '\n';
	          }
	        } else if (typeof readline == 'function') {
	          // Command line.
	          result = readline();
	          if (result !== null) {
	            result += '\n';
	          }
	        }
	        if (!result) {
	          return null;
	        }
	        FS_stdin_getChar_buffer = intArrayFromString(result, true);
	      }
	      return FS_stdin_getChar_buffer.shift();
	    };
	  var TTY = {
	  ttys:[],
	  init() {
	        // https://github.com/emscripten-core/emscripten/pull/1555
	        // if (ENVIRONMENT_IS_NODE) {
	        //   // currently, FS.init does not distinguish if process.stdin is a file or TTY
	        //   // device, it always assumes it's a TTY device. because of this, we're forcing
	        //   // process.stdin to UTF8 encoding to at least make stdin reading compatible
	        //   // with text files until FS.init can be refactored.
	        //   process.stdin.setEncoding('utf8');
	        // }
	      },
	  shutdown() {
	        // https://github.com/emscripten-core/emscripten/pull/1555
	        // if (ENVIRONMENT_IS_NODE) {
	        //   // inolen: any idea as to why node -e 'process.stdin.read()' wouldn't exit immediately (with process.stdin being a tty)?
	        //   // isaacs: because now it's reading from the stream, you've expressed interest in it, so that read() kicks off a _read() which creates a ReadReq operation
	        //   // inolen: I thought read() in that case was a synchronous operation that just grabbed some amount of buffered data if it exists?
	        //   // isaacs: it is. but it also triggers a _read() call, which calls readStart() on the handle
	        //   // isaacs: do process.stdin.pause() and i'd think it'd probably close the pending call
	        //   process.stdin.pause();
	        // }
	      },
	  register(dev, ops) {
	        TTY.ttys[dev] = { input: [], output: [], ops: ops };
	        FS.registerDevice(dev, TTY.stream_ops);
	      },
	  stream_ops:{
	  open(stream) {
	          var tty = TTY.ttys[stream.node.rdev];
	          if (!tty) {
	            throw new FS.ErrnoError(43);
	          }
	          stream.tty = tty;
	          stream.seekable = false;
	        },
	  close(stream) {
	          // flush any pending line data
	          stream.tty.ops.fsync(stream.tty);
	        },
	  fsync(stream) {
	          stream.tty.ops.fsync(stream.tty);
	        },
	  read(stream, buffer, offset, length, pos /* ignored */) {
	          if (!stream.tty || !stream.tty.ops.get_char) {
	            throw new FS.ErrnoError(60);
	          }
	          var bytesRead = 0;
	          for (var i = 0; i < length; i++) {
	            var result;
	            try {
	              result = stream.tty.ops.get_char(stream.tty);
	            } catch (e) {
	              throw new FS.ErrnoError(29);
	            }
	            if (result === undefined && bytesRead === 0) {
	              throw new FS.ErrnoError(6);
	            }
	            if (result === null || result === undefined) break;
	            bytesRead++;
	            buffer[offset+i] = result;
	          }
	          if (bytesRead) {
	            stream.node.timestamp = Date.now();
	          }
	          return bytesRead;
	        },
	  write(stream, buffer, offset, length, pos) {
	          if (!stream.tty || !stream.tty.ops.put_char) {
	            throw new FS.ErrnoError(60);
	          }
	          try {
	            for (var i = 0; i < length; i++) {
	              stream.tty.ops.put_char(stream.tty, buffer[offset+i]);
	            }
	          } catch (e) {
	            throw new FS.ErrnoError(29);
	          }
	          if (length) {
	            stream.node.timestamp = Date.now();
	          }
	          return i;
	        },
	  },
	  default_tty_ops:{
	  get_char(tty) {
	          return FS_stdin_getChar();
	        },
	  put_char(tty, val) {
	          if (val === null || val === 10) {
	            out(UTF8ArrayToString(tty.output, 0));
	            tty.output = [];
	          } else {
	            if (val != 0) tty.output.push(val); // val == 0 would cut text output off in the middle.
	          }
	        },
	  fsync(tty) {
	          if (tty.output && tty.output.length > 0) {
	            out(UTF8ArrayToString(tty.output, 0));
	            tty.output = [];
	          }
	        },
	  ioctl_tcgets(tty) {
	          // typical setting
	          return {
	            c_iflag: 25856,
	            c_oflag: 5,
	            c_cflag: 191,
	            c_lflag: 35387,
	            c_cc: [
	              0x03, 0x1c, 0x7f, 0x15, 0x04, 0x00, 0x01, 0x00, 0x11, 0x13, 0x1a, 0x00,
	              0x12, 0x0f, 0x17, 0x16, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
	              0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
	            ]
	          };
	        },
	  ioctl_tcsets(tty, optional_actions, data) {
	          // currently just ignore
	          return 0;
	        },
	  ioctl_tiocgwinsz(tty) {
	          return [24, 80];
	        },
	  },
	  default_tty1_ops:{
	  put_char(tty, val) {
	          if (val === null || val === 10) {
	            err(UTF8ArrayToString(tty.output, 0));
	            tty.output = [];
	          } else {
	            if (val != 0) tty.output.push(val);
	          }
	        },
	  fsync(tty) {
	          if (tty.output && tty.output.length > 0) {
	            err(UTF8ArrayToString(tty.output, 0));
	            tty.output = [];
	          }
	        },
	  },
	  };
	  
	  
	  var zeroMemory = (address, size) => {
	      HEAPU8.fill(0, address, address + size);
	      return address;
	    };
	  
	  var alignMemory = (size, alignment) => {
	      return Math.ceil(size / alignment) * alignment;
	    };
	  var mmapAlloc = (size) => {
	      size = alignMemory(size, 65536);
	      var ptr = _emscripten_builtin_memalign(65536, size);
	      if (!ptr) return 0;
	      return zeroMemory(ptr, size);
	    };
	  var MEMFS = {
	  ops_table:null,
	  mount(mount) {
	        return MEMFS.createNode(null, '/', 16384 | 511 /* 0777 */, 0);
	      },
	  createNode(parent, name, mode, dev) {
	        if (FS.isBlkdev(mode) || FS.isFIFO(mode)) {
	          // no supported
	          throw new FS.ErrnoError(63);
	        }
	        MEMFS.ops_table ||= {
	          dir: {
	            node: {
	              getattr: MEMFS.node_ops.getattr,
	              setattr: MEMFS.node_ops.setattr,
	              lookup: MEMFS.node_ops.lookup,
	              mknod: MEMFS.node_ops.mknod,
	              rename: MEMFS.node_ops.rename,
	              unlink: MEMFS.node_ops.unlink,
	              rmdir: MEMFS.node_ops.rmdir,
	              readdir: MEMFS.node_ops.readdir,
	              symlink: MEMFS.node_ops.symlink
	            },
	            stream: {
	              llseek: MEMFS.stream_ops.llseek
	            }
	          },
	          file: {
	            node: {
	              getattr: MEMFS.node_ops.getattr,
	              setattr: MEMFS.node_ops.setattr
	            },
	            stream: {
	              llseek: MEMFS.stream_ops.llseek,
	              read: MEMFS.stream_ops.read,
	              write: MEMFS.stream_ops.write,
	              allocate: MEMFS.stream_ops.allocate,
	              mmap: MEMFS.stream_ops.mmap,
	              msync: MEMFS.stream_ops.msync
	            }
	          },
	          link: {
	            node: {
	              getattr: MEMFS.node_ops.getattr,
	              setattr: MEMFS.node_ops.setattr,
	              readlink: MEMFS.node_ops.readlink
	            },
	            stream: {}
	          },
	          chrdev: {
	            node: {
	              getattr: MEMFS.node_ops.getattr,
	              setattr: MEMFS.node_ops.setattr
	            },
	            stream: FS.chrdev_stream_ops
	          }
	        };
	        var node = FS.createNode(parent, name, mode, dev);
	        if (FS.isDir(node.mode)) {
	          node.node_ops = MEMFS.ops_table.dir.node;
	          node.stream_ops = MEMFS.ops_table.dir.stream;
	          node.contents = {};
	        } else if (FS.isFile(node.mode)) {
	          node.node_ops = MEMFS.ops_table.file.node;
	          node.stream_ops = MEMFS.ops_table.file.stream;
	          node.usedBytes = 0; // The actual number of bytes used in the typed array, as opposed to contents.length which gives the whole capacity.
	          // When the byte data of the file is populated, this will point to either a typed array, or a normal JS array. Typed arrays are preferred
	          // for performance, and used by default. However, typed arrays are not resizable like normal JS arrays are, so there is a small disk size
	          // penalty involved for appending file writes that continuously grow a file similar to std::vector capacity vs used -scheme.
	          node.contents = null; 
	        } else if (FS.isLink(node.mode)) {
	          node.node_ops = MEMFS.ops_table.link.node;
	          node.stream_ops = MEMFS.ops_table.link.stream;
	        } else if (FS.isChrdev(node.mode)) {
	          node.node_ops = MEMFS.ops_table.chrdev.node;
	          node.stream_ops = MEMFS.ops_table.chrdev.stream;
	        }
	        node.timestamp = Date.now();
	        // add the new node to the parent
	        if (parent) {
	          parent.contents[name] = node;
	          parent.timestamp = node.timestamp;
	        }
	        return node;
	      },
	  getFileDataAsTypedArray(node) {
	        if (!node.contents) return new Uint8Array(0);
	        if (node.contents.subarray) return node.contents.subarray(0, node.usedBytes); // Make sure to not return excess unused bytes.
	        return new Uint8Array(node.contents);
	      },
	  expandFileStorage(node, newCapacity) {
	        var prevCapacity = node.contents ? node.contents.length : 0;
	        if (prevCapacity >= newCapacity) return; // No need to expand, the storage was already large enough.
	        // Don't expand strictly to the given requested limit if it's only a very small increase, but instead geometrically grow capacity.
	        // For small filesizes (<1MB), perform size*2 geometric increase, but for large sizes, do a much more conservative size*1.125 increase to
	        // avoid overshooting the allocation cap by a very large margin.
	        var CAPACITY_DOUBLING_MAX = 1024 * 1024;
	        newCapacity = Math.max(newCapacity, (prevCapacity * (prevCapacity < CAPACITY_DOUBLING_MAX ? 2.0 : 1.125)) >>> 0);
	        if (prevCapacity != 0) newCapacity = Math.max(newCapacity, 256); // At minimum allocate 256b for each file when expanding.
	        var oldContents = node.contents;
	        node.contents = new Uint8Array(newCapacity); // Allocate new storage.
	        if (node.usedBytes > 0) node.contents.set(oldContents.subarray(0, node.usedBytes), 0); // Copy old data over to the new storage.
	      },
	  resizeFileStorage(node, newSize) {
	        if (node.usedBytes == newSize) return;
	        if (newSize == 0) {
	          node.contents = null; // Fully decommit when requesting a resize to zero.
	          node.usedBytes = 0;
	        } else {
	          var oldContents = node.contents;
	          node.contents = new Uint8Array(newSize); // Allocate new storage.
	          if (oldContents) {
	            node.contents.set(oldContents.subarray(0, Math.min(newSize, node.usedBytes))); // Copy old data over to the new storage.
	          }
	          node.usedBytes = newSize;
	        }
	      },
	  node_ops:{
	  getattr(node) {
	          var attr = {};
	          // device numbers reuse inode numbers.
	          attr.dev = FS.isChrdev(node.mode) ? node.id : 1;
	          attr.ino = node.id;
	          attr.mode = node.mode;
	          attr.nlink = 1;
	          attr.uid = 0;
	          attr.gid = 0;
	          attr.rdev = node.rdev;
	          if (FS.isDir(node.mode)) {
	            attr.size = 4096;
	          } else if (FS.isFile(node.mode)) {
	            attr.size = node.usedBytes;
	          } else if (FS.isLink(node.mode)) {
	            attr.size = node.link.length;
	          } else {
	            attr.size = 0;
	          }
	          attr.atime = new Date(node.timestamp);
	          attr.mtime = new Date(node.timestamp);
	          attr.ctime = new Date(node.timestamp);
	          // NOTE: In our implementation, st_blocks = Math.ceil(st_size/st_blksize),
	          //       but this is not required by the standard.
	          attr.blksize = 4096;
	          attr.blocks = Math.ceil(attr.size / attr.blksize);
	          return attr;
	        },
	  setattr(node, attr) {
	          if (attr.mode !== undefined) {
	            node.mode = attr.mode;
	          }
	          if (attr.timestamp !== undefined) {
	            node.timestamp = attr.timestamp;
	          }
	          if (attr.size !== undefined) {
	            MEMFS.resizeFileStorage(node, attr.size);
	          }
	        },
	  lookup(parent, name) {
	          throw FS.genericErrors[44];
	        },
	  mknod(parent, name, mode, dev) {
	          return MEMFS.createNode(parent, name, mode, dev);
	        },
	  rename(old_node, new_dir, new_name) {
	          // if we're overwriting a directory at new_name, make sure it's empty.
	          if (FS.isDir(old_node.mode)) {
	            var new_node;
	            try {
	              new_node = FS.lookupNode(new_dir, new_name);
	            } catch (e) {
	            }
	            if (new_node) {
	              for (var i in new_node.contents) {
	                throw new FS.ErrnoError(55);
	              }
	            }
	          }
	          // do the internal rewiring
	          delete old_node.parent.contents[old_node.name];
	          old_node.parent.timestamp = Date.now();
	          old_node.name = new_name;
	          new_dir.contents[new_name] = old_node;
	          new_dir.timestamp = old_node.parent.timestamp;
	          old_node.parent = new_dir;
	        },
	  unlink(parent, name) {
	          delete parent.contents[name];
	          parent.timestamp = Date.now();
	        },
	  rmdir(parent, name) {
	          var node = FS.lookupNode(parent, name);
	          for (var i in node.contents) {
	            throw new FS.ErrnoError(55);
	          }
	          delete parent.contents[name];
	          parent.timestamp = Date.now();
	        },
	  readdir(node) {
	          var entries = ['.', '..'];
	          for (var key of Object.keys(node.contents)) {
	            entries.push(key);
	          }
	          return entries;
	        },
	  symlink(parent, newname, oldpath) {
	          var node = MEMFS.createNode(parent, newname, 511 /* 0777 */ | 40960, 0);
	          node.link = oldpath;
	          return node;
	        },
	  readlink(node) {
	          if (!FS.isLink(node.mode)) {
	            throw new FS.ErrnoError(28);
	          }
	          return node.link;
	        },
	  },
	  stream_ops:{
	  read(stream, buffer, offset, length, position) {
	          var contents = stream.node.contents;
	          if (position >= stream.node.usedBytes) return 0;
	          var size = Math.min(stream.node.usedBytes - position, length);
	          if (size > 8 && contents.subarray) { // non-trivial, and typed array
	            buffer.set(contents.subarray(position, position + size), offset);
	          } else {
	            for (var i = 0; i < size; i++) buffer[offset + i] = contents[position + i];
	          }
	          return size;
	        },
	  write(stream, buffer, offset, length, position, canOwn) {
	          // If the buffer is located in main memory (HEAP), and if
	          // memory can grow, we can't hold on to references of the
	          // memory buffer, as they may get invalidated. That means we
	          // need to do copy its contents.
	          if (buffer.buffer === HEAP8.buffer) {
	            canOwn = false;
	          }
	  
	          if (!length) return 0;
	          var node = stream.node;
	          node.timestamp = Date.now();
	  
	          if (buffer.subarray && (!node.contents || node.contents.subarray)) { // This write is from a typed array to a typed array?
	            if (canOwn) {
	              node.contents = buffer.subarray(offset, offset + length);
	              node.usedBytes = length;
	              return length;
	            } else if (node.usedBytes === 0 && position === 0) { // If this is a simple first write to an empty file, do a fast set since we don't need to care about old data.
	              node.contents = buffer.slice(offset, offset + length);
	              node.usedBytes = length;
	              return length;
	            } else if (position + length <= node.usedBytes) { // Writing to an already allocated and used subrange of the file?
	              node.contents.set(buffer.subarray(offset, offset + length), position);
	              return length;
	            }
	          }
	  
	          // Appending to an existing file and we need to reallocate, or source data did not come as a typed array.
	          MEMFS.expandFileStorage(node, position+length);
	          if (node.contents.subarray && buffer.subarray) {
	            // Use typed array write which is available.
	            node.contents.set(buffer.subarray(offset, offset + length), position);
	          } else {
	            for (var i = 0; i < length; i++) {
	             node.contents[position + i] = buffer[offset + i]; // Or fall back to manual write if not.
	            }
	          }
	          node.usedBytes = Math.max(node.usedBytes, position + length);
	          return length;
	        },
	  llseek(stream, offset, whence) {
	          var position = offset;
	          if (whence === 1) {
	            position += stream.position;
	          } else if (whence === 2) {
	            if (FS.isFile(stream.node.mode)) {
	              position += stream.node.usedBytes;
	            }
	          }
	          if (position < 0) {
	            throw new FS.ErrnoError(28);
	          }
	          return position;
	        },
	  allocate(stream, offset, length) {
	          MEMFS.expandFileStorage(stream.node, offset + length);
	          stream.node.usedBytes = Math.max(stream.node.usedBytes, offset + length);
	        },
	  mmap(stream, length, position, prot, flags) {
	          if (!FS.isFile(stream.node.mode)) {
	            throw new FS.ErrnoError(43);
	          }
	          var ptr;
	          var allocated;
	          var contents = stream.node.contents;
	          // Only make a new copy when MAP_PRIVATE is specified.
	          if (!(flags & 2) && contents.buffer === HEAP8.buffer) {
	            // We can't emulate MAP_SHARED when the file is not backed by the
	            // buffer we're mapping to (e.g. the HEAP buffer).
	            allocated = false;
	            ptr = contents.byteOffset;
	          } else {
	            // Try to avoid unnecessary slices.
	            if (position > 0 || position + length < contents.length) {
	              if (contents.subarray) {
	                contents = contents.subarray(position, position + length);
	              } else {
	                contents = Array.prototype.slice.call(contents, position, position + length);
	              }
	            }
	            allocated = true;
	            ptr = mmapAlloc(length);
	            if (!ptr) {
	              throw new FS.ErrnoError(48);
	            }
	            HEAP8.set(contents, ptr);
	          }
	          return { ptr, allocated };
	        },
	  msync(stream, buffer, offset, length, mmapFlags) {
	          MEMFS.stream_ops.write(stream, buffer, 0, length, offset, false);
	          // should we check if bytesWritten and length are the same?
	          return 0;
	        },
	  },
	  };
	  
	  /** @param {boolean=} noRunDep */
	  var asyncLoad = (url, onload, onerror, noRunDep) => {
	      var dep = getUniqueRunDependency(`al ${url}`) ;
	      readAsync(url, (arrayBuffer) => {
	        onload(new Uint8Array(arrayBuffer));
	        if (dep) removeRunDependency();
	      }, (event) => {
	        if (onerror) {
	          onerror();
	        } else {
	          throw `Loading data file "${url}" failed.`;
	        }
	      });
	      if (dep) addRunDependency();
	    };
	  
	  
	  var FS_createDataFile = (parent, name, fileData, canRead, canWrite, canOwn) => {
	      FS.createDataFile(parent, name, fileData, canRead, canWrite, canOwn);
	    };
	  
	  var preloadPlugins = Module['preloadPlugins'] || [];
	  var FS_handledByPreloadPlugin = (byteArray, fullname, finish, onerror) => {
	      // Ensure plugins are ready.
	      if (typeof Browser != 'undefined') Browser.init();
	  
	      var handled = false;
	      preloadPlugins.forEach((plugin) => {
	        if (handled) return;
	        if (plugin['canHandle'](fullname)) {
	          plugin['handle'](byteArray, fullname, finish, onerror);
	          handled = true;
	        }
	      });
	      return handled;
	    };
	  var FS_createPreloadedFile = (parent, name, url, canRead, canWrite, onload, onerror, dontCreateFile, canOwn, preFinish) => {
	      // TODO we should allow people to just pass in a complete filename instead
	      // of parent and name being that we just join them anyways
	      var fullname = name ? PATH_FS.resolve(PATH.join2(parent, name)) : parent;
	      function processData(byteArray) {
	        function finish(byteArray) {
	          preFinish?.();
	          if (!dontCreateFile) {
	            FS_createDataFile(parent, name, byteArray, canRead, canWrite, canOwn);
	          }
	          onload?.();
	          removeRunDependency();
	        }
	        if (FS_handledByPreloadPlugin(byteArray, fullname, finish, () => {
	          onerror?.();
	          removeRunDependency();
	        })) {
	          return;
	        }
	        finish(byteArray);
	      }
	      addRunDependency();
	      if (typeof url == 'string') {
	        asyncLoad(url, processData, onerror);
	      } else {
	        processData(url);
	      }
	    };
	  
	  var FS_modeStringToFlags = (str) => {
	      var flagModes = {
	        'r': 0,
	        'r+': 2,
	        'w': 512 | 64 | 1,
	        'w+': 512 | 64 | 2,
	        'a': 1024 | 64 | 1,
	        'a+': 1024 | 64 | 2,
	      };
	      var flags = flagModes[str];
	      if (typeof flags == 'undefined') {
	        throw new Error(`Unknown file open mode: ${str}`);
	      }
	      return flags;
	    };
	  
	  var FS_getMode = (canRead, canWrite) => {
	      var mode = 0;
	      if (canRead) mode |= 292 | 73;
	      if (canWrite) mode |= 146;
	      return mode;
	    };
	  
	  
	  
	  var FS = {
	  root:null,
	  mounts:[],
	  devices:{
	  },
	  streams:[],
	  nextInode:1,
	  nameTable:null,
	  currentPath:"/",
	  initialized:false,
	  ignorePermissions:true,
	  ErrnoError:class {
	        // We set the `name` property to be able to identify `FS.ErrnoError`
	        // - the `name` is a standard ECMA-262 property of error objects. Kind of good to have it anyway.
	        // - when using PROXYFS, an error can come from an underlying FS
	        // as different FS objects have their own FS.ErrnoError each,
	        // the test `err instanceof FS.ErrnoError` won't detect an error coming from another filesystem, causing bugs.
	        // we'll use the reliable test `err.name == "ErrnoError"` instead
	        constructor(errno) {
	          // TODO(sbc): Use the inline member declaration syntax once we
	          // support it in acorn and closure.
	          this.name = 'ErrnoError';
	          this.errno = errno;
	        }
	      },
	  genericErrors:{
	  },
	  filesystems:null,
	  syncFSRequests:0,
	  FSStream:class {
	        constructor() {
	          // TODO(https://github.com/emscripten-core/emscripten/issues/21414):
	          // Use inline field declarations.
	          this.shared = {};
	        }
	        get object() {
	          return this.node;
	        }
	        set object(val) {
	          this.node = val;
	        }
	        get isRead() {
	          return (this.flags & 2097155) !== 1;
	        }
	        get isWrite() {
	          return (this.flags & 2097155) !== 0;
	        }
	        get isAppend() {
	          return (this.flags & 1024);
	        }
	        get flags() {
	          return this.shared.flags;
	        }
	        set flags(val) {
	          this.shared.flags = val;
	        }
	        get position() {
	          return this.shared.position;
	        }
	        set position(val) {
	          this.shared.position = val;
	        }
	      },
	  FSNode:class {
	        constructor(parent, name, mode, rdev) {
	          if (!parent) {
	            parent = this;  // root node sets parent to itself
	          }
	          this.parent = parent;
	          this.mount = parent.mount;
	          this.mounted = null;
	          this.id = FS.nextInode++;
	          this.name = name;
	          this.mode = mode;
	          this.node_ops = {};
	          this.stream_ops = {};
	          this.rdev = rdev;
	          this.readMode = 292/*292*/ | 73/*73*/;
	          this.writeMode = 146/*146*/;
	        }
	        get read() {
	          return (this.mode & this.readMode) === this.readMode;
	        }
	        set read(val) {
	          val ? this.mode |= this.readMode : this.mode &= ~this.readMode;
	        }
	        get write() {
	          return (this.mode & this.writeMode) === this.writeMode;
	        }
	        set write(val) {
	          val ? this.mode |= this.writeMode : this.mode &= ~this.writeMode;
	        }
	        get isFolder() {
	          return FS.isDir(this.mode);
	        }
	        get isDevice() {
	          return FS.isChrdev(this.mode);
	        }
	      },
	  lookupPath(path, opts = {}) {
	        path = PATH_FS.resolve(path);
	  
	        if (!path) return { path: '', node: null };
	  
	        var defaults = {
	          follow_mount: true,
	          recurse_count: 0
	        };
	        opts = Object.assign(defaults, opts);
	  
	        if (opts.recurse_count > 8) {  // max recursive lookup of 8
	          throw new FS.ErrnoError(32);
	        }
	  
	        // split the absolute path
	        var parts = path.split('/').filter((p) => !!p);
	  
	        // start at the root
	        var current = FS.root;
	        var current_path = '/';
	  
	        for (var i = 0; i < parts.length; i++) {
	          var islast = (i === parts.length-1);
	          if (islast && opts.parent) {
	            // stop resolving
	            break;
	          }
	  
	          current = FS.lookupNode(current, parts[i]);
	          current_path = PATH.join2(current_path, parts[i]);
	  
	          // jump to the mount's root node if this is a mountpoint
	          if (FS.isMountpoint(current)) {
	            if (!islast || (islast && opts.follow_mount)) {
	              current = current.mounted.root;
	            }
	          }
	  
	          // by default, lookupPath will not follow a symlink if it is the final path component.
	          // setting opts.follow = true will override this behavior.
	          if (!islast || opts.follow) {
	            var count = 0;
	            while (FS.isLink(current.mode)) {
	              var link = FS.readlink(current_path);
	              current_path = PATH_FS.resolve(PATH.dirname(current_path), link);
	  
	              var lookup = FS.lookupPath(current_path, { recurse_count: opts.recurse_count + 1 });
	              current = lookup.node;
	  
	              if (count++ > 40) {  // limit max consecutive symlinks to 40 (SYMLOOP_MAX).
	                throw new FS.ErrnoError(32);
	              }
	            }
	          }
	        }
	  
	        return { path: current_path, node: current };
	      },
	  getPath(node) {
	        var path;
	        while (true) {
	          if (FS.isRoot(node)) {
	            var mount = node.mount.mountpoint;
	            if (!path) return mount;
	            return mount[mount.length-1] !== '/' ? `${mount}/${path}` : mount + path;
	          }
	          path = path ? `${node.name}/${path}` : node.name;
	          node = node.parent;
	        }
	      },
	  hashName(parentid, name) {
	        var hash = 0;
	  
	        for (var i = 0; i < name.length; i++) {
	          hash = ((hash << 5) - hash + name.charCodeAt(i)) | 0;
	        }
	        return ((parentid + hash) >>> 0) % FS.nameTable.length;
	      },
	  hashAddNode(node) {
	        var hash = FS.hashName(node.parent.id, node.name);
	        node.name_next = FS.nameTable[hash];
	        FS.nameTable[hash] = node;
	      },
	  hashRemoveNode(node) {
	        var hash = FS.hashName(node.parent.id, node.name);
	        if (FS.nameTable[hash] === node) {
	          FS.nameTable[hash] = node.name_next;
	        } else {
	          var current = FS.nameTable[hash];
	          while (current) {
	            if (current.name_next === node) {
	              current.name_next = node.name_next;
	              break;
	            }
	            current = current.name_next;
	          }
	        }
	      },
	  lookupNode(parent, name) {
	        var errCode = FS.mayLookup(parent);
	        if (errCode) {
	          throw new FS.ErrnoError(errCode);
	        }
	        var hash = FS.hashName(parent.id, name);
	        for (var node = FS.nameTable[hash]; node; node = node.name_next) {
	          var nodeName = node.name;
	          if (node.parent.id === parent.id && nodeName === name) {
	            return node;
	          }
	        }
	        // if we failed to find it in the cache, call into the VFS
	        return FS.lookup(parent, name);
	      },
	  createNode(parent, name, mode, rdev) {
	        var node = new FS.FSNode(parent, name, mode, rdev);
	  
	        FS.hashAddNode(node);
	  
	        return node;
	      },
	  destroyNode(node) {
	        FS.hashRemoveNode(node);
	      },
	  isRoot(node) {
	        return node === node.parent;
	      },
	  isMountpoint(node) {
	        return !!node.mounted;
	      },
	  isFile(mode) {
	        return (mode & 61440) === 32768;
	      },
	  isDir(mode) {
	        return (mode & 61440) === 16384;
	      },
	  isLink(mode) {
	        return (mode & 61440) === 40960;
	      },
	  isChrdev(mode) {
	        return (mode & 61440) === 8192;
	      },
	  isBlkdev(mode) {
	        return (mode & 61440) === 24576;
	      },
	  isFIFO(mode) {
	        return (mode & 61440) === 4096;
	      },
	  isSocket(mode) {
	        return (mode & 49152) === 49152;
	      },
	  flagsToPermissionString(flag) {
	        var perms = ['r', 'w', 'rw'][flag & 3];
	        if ((flag & 512)) {
	          perms += 'w';
	        }
	        return perms;
	      },
	  nodePermissions(node, perms) {
	        if (FS.ignorePermissions) {
	          return 0;
	        }
	        // return 0 if any user, group or owner bits are set.
	        if (perms.includes('r') && !(node.mode & 292)) {
	          return 2;
	        } else if (perms.includes('w') && !(node.mode & 146)) {
	          return 2;
	        } else if (perms.includes('x') && !(node.mode & 73)) {
	          return 2;
	        }
	        return 0;
	      },
	  mayLookup(dir) {
	        if (!FS.isDir(dir.mode)) return 54;
	        var errCode = FS.nodePermissions(dir, 'x');
	        if (errCode) return errCode;
	        if (!dir.node_ops.lookup) return 2;
	        return 0;
	      },
	  mayCreate(dir, name) {
	        try {
	          var node = FS.lookupNode(dir, name);
	          return 20;
	        } catch (e) {
	        }
	        return FS.nodePermissions(dir, 'wx');
	      },
	  mayDelete(dir, name, isdir) {
	        var node;
	        try {
	          node = FS.lookupNode(dir, name);
	        } catch (e) {
	          return e.errno;
	        }
	        var errCode = FS.nodePermissions(dir, 'wx');
	        if (errCode) {
	          return errCode;
	        }
	        if (isdir) {
	          if (!FS.isDir(node.mode)) {
	            return 54;
	          }
	          if (FS.isRoot(node) || FS.getPath(node) === FS.cwd()) {
	            return 10;
	          }
	        } else {
	          if (FS.isDir(node.mode)) {
	            return 31;
	          }
	        }
	        return 0;
	      },
	  mayOpen(node, flags) {
	        if (!node) {
	          return 44;
	        }
	        if (FS.isLink(node.mode)) {
	          return 32;
	        } else if (FS.isDir(node.mode)) {
	          if (FS.flagsToPermissionString(flags) !== 'r' || // opening for write
	              (flags & 512)) { // TODO: check for O_SEARCH? (== search for dir only)
	            return 31;
	          }
	        }
	        return FS.nodePermissions(node, FS.flagsToPermissionString(flags));
	      },
	  MAX_OPEN_FDS:4096,
	  nextfd() {
	        for (var fd = 0; fd <= FS.MAX_OPEN_FDS; fd++) {
	          if (!FS.streams[fd]) {
	            return fd;
	          }
	        }
	        throw new FS.ErrnoError(33);
	      },
	  getStreamChecked(fd) {
	        var stream = FS.getStream(fd);
	        if (!stream) {
	          throw new FS.ErrnoError(8);
	        }
	        return stream;
	      },
	  getStream:(fd) => FS.streams[fd],
	  createStream(stream, fd = -1) {
	  
	        // clone it, so we can return an instance of FSStream
	        stream = Object.assign(new FS.FSStream(), stream);
	        if (fd == -1) {
	          fd = FS.nextfd();
	        }
	        stream.fd = fd;
	        FS.streams[fd] = stream;
	        return stream;
	      },
	  closeStream(fd) {
	        FS.streams[fd] = null;
	      },
	  dupStream(origStream, fd = -1) {
	        var stream = FS.createStream(origStream, fd);
	        stream.stream_ops?.dup?.(stream);
	        return stream;
	      },
	  chrdev_stream_ops:{
	  open(stream) {
	          var device = FS.getDevice(stream.node.rdev);
	          // override node's stream ops with the device's
	          stream.stream_ops = device.stream_ops;
	          // forward the open call
	          stream.stream_ops.open?.(stream);
	        },
	  llseek() {
	          throw new FS.ErrnoError(70);
	        },
	  },
	  major:(dev) => ((dev) >> 8),
	  minor:(dev) => ((dev) & 0xff),
	  makedev:(ma, mi) => ((ma) << 8 | (mi)),
	  registerDevice(dev, ops) {
	        FS.devices[dev] = { stream_ops: ops };
	      },
	  getDevice:(dev) => FS.devices[dev],
	  getMounts(mount) {
	        var mounts = [];
	        var check = [mount];
	  
	        while (check.length) {
	          var m = check.pop();
	  
	          mounts.push(m);
	  
	          check.push(...m.mounts);
	        }
	  
	        return mounts;
	      },
	  syncfs(populate, callback) {
	        if (typeof populate == 'function') {
	          callback = populate;
	          populate = false;
	        }
	  
	        FS.syncFSRequests++;
	  
	        if (FS.syncFSRequests > 1) {
	          err(`warning: ${FS.syncFSRequests} FS.syncfs operations in flight at once, probably just doing extra work`);
	        }
	  
	        var mounts = FS.getMounts(FS.root.mount);
	        var completed = 0;
	  
	        function doCallback(errCode) {
	          FS.syncFSRequests--;
	          return callback(errCode);
	        }
	  
	        function done(errCode) {
	          if (errCode) {
	            if (!done.errored) {
	              done.errored = true;
	              return doCallback(errCode);
	            }
	            return;
	          }
	          if (++completed >= mounts.length) {
	            doCallback(null);
	          }
	        }  
	        // sync all mounts
	        mounts.forEach((mount) => {
	          if (!mount.type.syncfs) {
	            return done(null);
	          }
	          mount.type.syncfs(mount, populate, done);
	        });
	      },
	  mount(type, opts, mountpoint) {
	        var root = mountpoint === '/';
	        var pseudo = !mountpoint;
	        var node;
	  
	        if (root && FS.root) {
	          throw new FS.ErrnoError(10);
	        } else if (!root && !pseudo) {
	          var lookup = FS.lookupPath(mountpoint, { follow_mount: false });
	  
	          mountpoint = lookup.path;  // use the absolute path
	          node = lookup.node;
	  
	          if (FS.isMountpoint(node)) {
	            throw new FS.ErrnoError(10);
	          }
	  
	          if (!FS.isDir(node.mode)) {
	            throw new FS.ErrnoError(54);
	          }
	        }
	  
	        var mount = {
	          type,
	          opts,
	          mountpoint,
	          mounts: []
	        };
	  
	        // create a root node for the fs
	        var mountRoot = type.mount(mount);
	        mountRoot.mount = mount;
	        mount.root = mountRoot;
	  
	        if (root) {
	          FS.root = mountRoot;
	        } else if (node) {
	          // set as a mountpoint
	          node.mounted = mount;
	  
	          // add the new mount to the current mount's children
	          if (node.mount) {
	            node.mount.mounts.push(mount);
	          }
	        }
	  
	        return mountRoot;
	      },
	  unmount(mountpoint) {
	        var lookup = FS.lookupPath(mountpoint, { follow_mount: false });
	  
	        if (!FS.isMountpoint(lookup.node)) {
	          throw new FS.ErrnoError(28);
	        }
	  
	        // destroy the nodes for this mount, and all its child mounts
	        var node = lookup.node;
	        var mount = node.mounted;
	        var mounts = FS.getMounts(mount);
	  
	        Object.keys(FS.nameTable).forEach((hash) => {
	          var current = FS.nameTable[hash];
	  
	          while (current) {
	            var next = current.name_next;
	  
	            if (mounts.includes(current.mount)) {
	              FS.destroyNode(current);
	            }
	  
	            current = next;
	          }
	        });
	  
	        // no longer a mountpoint
	        node.mounted = null;
	  
	        // remove this mount from the child mounts
	        var idx = node.mount.mounts.indexOf(mount);
	        node.mount.mounts.splice(idx, 1);
	      },
	  lookup(parent, name) {
	        return parent.node_ops.lookup(parent, name);
	      },
	  mknod(path, mode, dev) {
	        var lookup = FS.lookupPath(path, { parent: true });
	        var parent = lookup.node;
	        var name = PATH.basename(path);
	        if (!name || name === '.' || name === '..') {
	          throw new FS.ErrnoError(28);
	        }
	        var errCode = FS.mayCreate(parent, name);
	        if (errCode) {
	          throw new FS.ErrnoError(errCode);
	        }
	        if (!parent.node_ops.mknod) {
	          throw new FS.ErrnoError(63);
	        }
	        return parent.node_ops.mknod(parent, name, mode, dev);
	      },
	  create(path, mode) {
	        mode = mode !== undefined ? mode : 438 /* 0666 */;
	        mode &= 4095;
	        mode |= 32768;
	        return FS.mknod(path, mode, 0);
	      },
	  mkdir(path, mode) {
	        mode = mode !== undefined ? mode : 511 /* 0777 */;
	        mode &= 511 | 512;
	        mode |= 16384;
	        return FS.mknod(path, mode, 0);
	      },
	  mkdirTree(path, mode) {
	        var dirs = path.split('/');
	        var d = '';
	        for (var i = 0; i < dirs.length; ++i) {
	          if (!dirs[i]) continue;
	          d += '/' + dirs[i];
	          try {
	            FS.mkdir(d, mode);
	          } catch(e) {
	            if (e.errno != 20) throw e;
	          }
	        }
	      },
	  mkdev(path, mode, dev) {
	        if (typeof dev == 'undefined') {
	          dev = mode;
	          mode = 438 /* 0666 */;
	        }
	        mode |= 8192;
	        return FS.mknod(path, mode, dev);
	      },
	  symlink(oldpath, newpath) {
	        if (!PATH_FS.resolve(oldpath)) {
	          throw new FS.ErrnoError(44);
	        }
	        var lookup = FS.lookupPath(newpath, { parent: true });
	        var parent = lookup.node;
	        if (!parent) {
	          throw new FS.ErrnoError(44);
	        }
	        var newname = PATH.basename(newpath);
	        var errCode = FS.mayCreate(parent, newname);
	        if (errCode) {
	          throw new FS.ErrnoError(errCode);
	        }
	        if (!parent.node_ops.symlink) {
	          throw new FS.ErrnoError(63);
	        }
	        return parent.node_ops.symlink(parent, newname, oldpath);
	      },
	  rename(old_path, new_path) {
	        var old_dirname = PATH.dirname(old_path);
	        var new_dirname = PATH.dirname(new_path);
	        var old_name = PATH.basename(old_path);
	        var new_name = PATH.basename(new_path);
	        // parents must exist
	        var lookup, old_dir, new_dir;
	  
	        // let the errors from non existent directories percolate up
	        lookup = FS.lookupPath(old_path, { parent: true });
	        old_dir = lookup.node;
	        lookup = FS.lookupPath(new_path, { parent: true });
	        new_dir = lookup.node;
	  
	        if (!old_dir || !new_dir) throw new FS.ErrnoError(44);
	        // need to be part of the same mount
	        if (old_dir.mount !== new_dir.mount) {
	          throw new FS.ErrnoError(75);
	        }
	        // source must exist
	        var old_node = FS.lookupNode(old_dir, old_name);
	        // old path should not be an ancestor of the new path
	        var relative = PATH_FS.relative(old_path, new_dirname);
	        if (relative.charAt(0) !== '.') {
	          throw new FS.ErrnoError(28);
	        }
	        // new path should not be an ancestor of the old path
	        relative = PATH_FS.relative(new_path, old_dirname);
	        if (relative.charAt(0) !== '.') {
	          throw new FS.ErrnoError(55);
	        }
	        // see if the new path already exists
	        var new_node;
	        try {
	          new_node = FS.lookupNode(new_dir, new_name);
	        } catch (e) {
	          // not fatal
	        }
	        // early out if nothing needs to change
	        if (old_node === new_node) {
	          return;
	        }
	        // we'll need to delete the old entry
	        var isdir = FS.isDir(old_node.mode);
	        var errCode = FS.mayDelete(old_dir, old_name, isdir);
	        if (errCode) {
	          throw new FS.ErrnoError(errCode);
	        }
	        // need delete permissions if we'll be overwriting.
	        // need create permissions if new doesn't already exist.
	        errCode = new_node ?
	          FS.mayDelete(new_dir, new_name, isdir) :
	          FS.mayCreate(new_dir, new_name);
	        if (errCode) {
	          throw new FS.ErrnoError(errCode);
	        }
	        if (!old_dir.node_ops.rename) {
	          throw new FS.ErrnoError(63);
	        }
	        if (FS.isMountpoint(old_node) || (new_node && FS.isMountpoint(new_node))) {
	          throw new FS.ErrnoError(10);
	        }
	        // if we are going to change the parent, check write permissions
	        if (new_dir !== old_dir) {
	          errCode = FS.nodePermissions(old_dir, 'w');
	          if (errCode) {
	            throw new FS.ErrnoError(errCode);
	          }
	        }
	        // remove the node from the lookup hash
	        FS.hashRemoveNode(old_node);
	        // do the underlying fs rename
	        try {
	          old_dir.node_ops.rename(old_node, new_dir, new_name);
	        } catch (e) {
	          throw e;
	        } finally {
	          // add the node back to the hash (in case node_ops.rename
	          // changed its name)
	          FS.hashAddNode(old_node);
	        }
	      },
	  rmdir(path) {
	        var lookup = FS.lookupPath(path, { parent: true });
	        var parent = lookup.node;
	        var name = PATH.basename(path);
	        var node = FS.lookupNode(parent, name);
	        var errCode = FS.mayDelete(parent, name, true);
	        if (errCode) {
	          throw new FS.ErrnoError(errCode);
	        }
	        if (!parent.node_ops.rmdir) {
	          throw new FS.ErrnoError(63);
	        }
	        if (FS.isMountpoint(node)) {
	          throw new FS.ErrnoError(10);
	        }
	        parent.node_ops.rmdir(parent, name);
	        FS.destroyNode(node);
	      },
	  readdir(path) {
	        var lookup = FS.lookupPath(path, { follow: true });
	        var node = lookup.node;
	        if (!node.node_ops.readdir) {
	          throw new FS.ErrnoError(54);
	        }
	        return node.node_ops.readdir(node);
	      },
	  unlink(path) {
	        var lookup = FS.lookupPath(path, { parent: true });
	        var parent = lookup.node;
	        if (!parent) {
	          throw new FS.ErrnoError(44);
	        }
	        var name = PATH.basename(path);
	        var node = FS.lookupNode(parent, name);
	        var errCode = FS.mayDelete(parent, name, false);
	        if (errCode) {
	          // According to POSIX, we should map EISDIR to EPERM, but
	          // we instead do what Linux does (and we must, as we use
	          // the musl linux libc).
	          throw new FS.ErrnoError(errCode);
	        }
	        if (!parent.node_ops.unlink) {
	          throw new FS.ErrnoError(63);
	        }
	        if (FS.isMountpoint(node)) {
	          throw new FS.ErrnoError(10);
	        }
	        parent.node_ops.unlink(parent, name);
	        FS.destroyNode(node);
	      },
	  readlink(path) {
	        var lookup = FS.lookupPath(path);
	        var link = lookup.node;
	        if (!link) {
	          throw new FS.ErrnoError(44);
	        }
	        if (!link.node_ops.readlink) {
	          throw new FS.ErrnoError(28);
	        }
	        return PATH_FS.resolve(FS.getPath(link.parent), link.node_ops.readlink(link));
	      },
	  stat(path, dontFollow) {
	        var lookup = FS.lookupPath(path, { follow: !dontFollow });
	        var node = lookup.node;
	        if (!node) {
	          throw new FS.ErrnoError(44);
	        }
	        if (!node.node_ops.getattr) {
	          throw new FS.ErrnoError(63);
	        }
	        return node.node_ops.getattr(node);
	      },
	  lstat(path) {
	        return FS.stat(path, true);
	      },
	  chmod(path, mode, dontFollow) {
	        var node;
	        if (typeof path == 'string') {
	          var lookup = FS.lookupPath(path, { follow: !dontFollow });
	          node = lookup.node;
	        } else {
	          node = path;
	        }
	        if (!node.node_ops.setattr) {
	          throw new FS.ErrnoError(63);
	        }
	        node.node_ops.setattr(node, {
	          mode: (mode & 4095) | (node.mode & -4096),
	          timestamp: Date.now()
	        });
	      },
	  lchmod(path, mode) {
	        FS.chmod(path, mode, true);
	      },
	  fchmod(fd, mode) {
	        var stream = FS.getStreamChecked(fd);
	        FS.chmod(stream.node, mode);
	      },
	  chown(path, uid, gid, dontFollow) {
	        var node;
	        if (typeof path == 'string') {
	          var lookup = FS.lookupPath(path, { follow: !dontFollow });
	          node = lookup.node;
	        } else {
	          node = path;
	        }
	        if (!node.node_ops.setattr) {
	          throw new FS.ErrnoError(63);
	        }
	        node.node_ops.setattr(node, {
	          timestamp: Date.now()
	          // we ignore the uid / gid for now
	        });
	      },
	  lchown(path, uid, gid) {
	        FS.chown(path, uid, gid, true);
	      },
	  fchown(fd, uid, gid) {
	        var stream = FS.getStreamChecked(fd);
	        FS.chown(stream.node, uid, gid);
	      },
	  truncate(path, len) {
	        if (len < 0) {
	          throw new FS.ErrnoError(28);
	        }
	        var node;
	        if (typeof path == 'string') {
	          var lookup = FS.lookupPath(path, { follow: true });
	          node = lookup.node;
	        } else {
	          node = path;
	        }
	        if (!node.node_ops.setattr) {
	          throw new FS.ErrnoError(63);
	        }
	        if (FS.isDir(node.mode)) {
	          throw new FS.ErrnoError(31);
	        }
	        if (!FS.isFile(node.mode)) {
	          throw new FS.ErrnoError(28);
	        }
	        var errCode = FS.nodePermissions(node, 'w');
	        if (errCode) {
	          throw new FS.ErrnoError(errCode);
	        }
	        node.node_ops.setattr(node, {
	          size: len,
	          timestamp: Date.now()
	        });
	      },
	  ftruncate(fd, len) {
	        var stream = FS.getStreamChecked(fd);
	        if ((stream.flags & 2097155) === 0) {
	          throw new FS.ErrnoError(28);
	        }
	        FS.truncate(stream.node, len);
	      },
	  utime(path, atime, mtime) {
	        var lookup = FS.lookupPath(path, { follow: true });
	        var node = lookup.node;
	        node.node_ops.setattr(node, {
	          timestamp: Math.max(atime, mtime)
	        });
	      },
	  open(path, flags, mode) {
	        if (path === "") {
	          throw new FS.ErrnoError(44);
	        }
	        flags = typeof flags == 'string' ? FS_modeStringToFlags(flags) : flags;
	        mode = typeof mode == 'undefined' ? 438 /* 0666 */ : mode;
	        if ((flags & 64)) {
	          mode = (mode & 4095) | 32768;
	        } else {
	          mode = 0;
	        }
	        var node;
	        if (typeof path == 'object') {
	          node = path;
	        } else {
	          path = PATH.normalize(path);
	          try {
	            var lookup = FS.lookupPath(path, {
	              follow: !(flags & 131072)
	            });
	            node = lookup.node;
	          } catch (e) {
	            // ignore
	          }
	        }
	        // perhaps we need to create the node
	        var created = false;
	        if ((flags & 64)) {
	          if (node) {
	            // if O_CREAT and O_EXCL are set, error out if the node already exists
	            if ((flags & 128)) {
	              throw new FS.ErrnoError(20);
	            }
	          } else {
	            // node doesn't exist, try to create it
	            node = FS.mknod(path, mode, 0);
	            created = true;
	          }
	        }
	        if (!node) {
	          throw new FS.ErrnoError(44);
	        }
	        // can't truncate a device
	        if (FS.isChrdev(node.mode)) {
	          flags &= -513;
	        }
	        // if asked only for a directory, then this must be one
	        if ((flags & 65536) && !FS.isDir(node.mode)) {
	          throw new FS.ErrnoError(54);
	        }
	        // check permissions, if this is not a file we just created now (it is ok to
	        // create and write to a file with read-only permissions; it is read-only
	        // for later use)
	        if (!created) {
	          var errCode = FS.mayOpen(node, flags);
	          if (errCode) {
	            throw new FS.ErrnoError(errCode);
	          }
	        }
	        // do truncation if necessary
	        if ((flags & 512) && !created) {
	          FS.truncate(node, 0);
	        }
	        // we've already handled these, don't pass down to the underlying vfs
	        flags &= -131713;
	  
	        // register the stream with the filesystem
	        var stream = FS.createStream({
	          node,
	          path: FS.getPath(node),  // we want the absolute path to the node
	          flags,
	          seekable: true,
	          position: 0,
	          stream_ops: node.stream_ops,
	          // used by the file family libc calls (fopen, fwrite, ferror, etc.)
	          ungotten: [],
	          error: false
	        });
	        // call the new stream's open function
	        if (stream.stream_ops.open) {
	          stream.stream_ops.open(stream);
	        }
	        if (Module['logReadFiles'] && !(flags & 1)) {
	          if (!FS.readFiles) FS.readFiles = {};
	          if (!(path in FS.readFiles)) {
	            FS.readFiles[path] = 1;
	          }
	        }
	        return stream;
	      },
	  close(stream) {
	        if (FS.isClosed(stream)) {
	          throw new FS.ErrnoError(8);
	        }
	        if (stream.getdents) stream.getdents = null; // free readdir state
	        try {
	          if (stream.stream_ops.close) {
	            stream.stream_ops.close(stream);
	          }
	        } catch (e) {
	          throw e;
	        } finally {
	          FS.closeStream(stream.fd);
	        }
	        stream.fd = null;
	      },
	  isClosed(stream) {
	        return stream.fd === null;
	      },
	  llseek(stream, offset, whence) {
	        if (FS.isClosed(stream)) {
	          throw new FS.ErrnoError(8);
	        }
	        if (!stream.seekable || !stream.stream_ops.llseek) {
	          throw new FS.ErrnoError(70);
	        }
	        if (whence != 0 && whence != 1 && whence != 2) {
	          throw new FS.ErrnoError(28);
	        }
	        stream.position = stream.stream_ops.llseek(stream, offset, whence);
	        stream.ungotten = [];
	        return stream.position;
	      },
	  read(stream, buffer, offset, length, position) {
	        if (length < 0 || position < 0) {
	          throw new FS.ErrnoError(28);
	        }
	        if (FS.isClosed(stream)) {
	          throw new FS.ErrnoError(8);
	        }
	        if ((stream.flags & 2097155) === 1) {
	          throw new FS.ErrnoError(8);
	        }
	        if (FS.isDir(stream.node.mode)) {
	          throw new FS.ErrnoError(31);
	        }
	        if (!stream.stream_ops.read) {
	          throw new FS.ErrnoError(28);
	        }
	        var seeking = typeof position != 'undefined';
	        if (!seeking) {
	          position = stream.position;
	        } else if (!stream.seekable) {
	          throw new FS.ErrnoError(70);
	        }
	        var bytesRead = stream.stream_ops.read(stream, buffer, offset, length, position);
	        if (!seeking) stream.position += bytesRead;
	        return bytesRead;
	      },
	  write(stream, buffer, offset, length, position, canOwn) {
	        if (length < 0 || position < 0) {
	          throw new FS.ErrnoError(28);
	        }
	        if (FS.isClosed(stream)) {
	          throw new FS.ErrnoError(8);
	        }
	        if ((stream.flags & 2097155) === 0) {
	          throw new FS.ErrnoError(8);
	        }
	        if (FS.isDir(stream.node.mode)) {
	          throw new FS.ErrnoError(31);
	        }
	        if (!stream.stream_ops.write) {
	          throw new FS.ErrnoError(28);
	        }
	        if (stream.seekable && stream.flags & 1024) {
	          // seek to the end before writing in append mode
	          FS.llseek(stream, 0, 2);
	        }
	        var seeking = typeof position != 'undefined';
	        if (!seeking) {
	          position = stream.position;
	        } else if (!stream.seekable) {
	          throw new FS.ErrnoError(70);
	        }
	        var bytesWritten = stream.stream_ops.write(stream, buffer, offset, length, position, canOwn);
	        if (!seeking) stream.position += bytesWritten;
	        return bytesWritten;
	      },
	  allocate(stream, offset, length) {
	        if (FS.isClosed(stream)) {
	          throw new FS.ErrnoError(8);
	        }
	        if (offset < 0 || length <= 0) {
	          throw new FS.ErrnoError(28);
	        }
	        if ((stream.flags & 2097155) === 0) {
	          throw new FS.ErrnoError(8);
	        }
	        if (!FS.isFile(stream.node.mode) && !FS.isDir(stream.node.mode)) {
	          throw new FS.ErrnoError(43);
	        }
	        if (!stream.stream_ops.allocate) {
	          throw new FS.ErrnoError(138);
	        }
	        stream.stream_ops.allocate(stream, offset, length);
	      },
	  mmap(stream, length, position, prot, flags) {
	        // User requests writing to file (prot & PROT_WRITE != 0).
	        // Checking if we have permissions to write to the file unless
	        // MAP_PRIVATE flag is set. According to POSIX spec it is possible
	        // to write to file opened in read-only mode with MAP_PRIVATE flag,
	        // as all modifications will be visible only in the memory of
	        // the current process.
	        if ((prot & 2) !== 0
	            && (flags & 2) === 0
	            && (stream.flags & 2097155) !== 2) {
	          throw new FS.ErrnoError(2);
	        }
	        if ((stream.flags & 2097155) === 1) {
	          throw new FS.ErrnoError(2);
	        }
	        if (!stream.stream_ops.mmap) {
	          throw new FS.ErrnoError(43);
	        }
	        return stream.stream_ops.mmap(stream, length, position, prot, flags);
	      },
	  msync(stream, buffer, offset, length, mmapFlags) {
	        if (!stream.stream_ops.msync) {
	          return 0;
	        }
	        return stream.stream_ops.msync(stream, buffer, offset, length, mmapFlags);
	      },
	  ioctl(stream, cmd, arg) {
	        if (!stream.stream_ops.ioctl) {
	          throw new FS.ErrnoError(59);
	        }
	        return stream.stream_ops.ioctl(stream, cmd, arg);
	      },
	  readFile(path, opts = {}) {
	        opts.flags = opts.flags || 0;
	        opts.encoding = opts.encoding || 'binary';
	        if (opts.encoding !== 'utf8' && opts.encoding !== 'binary') {
	          throw new Error(`Invalid encoding type "${opts.encoding}"`);
	        }
	        var ret;
	        var stream = FS.open(path, opts.flags);
	        var stat = FS.stat(path);
	        var length = stat.size;
	        var buf = new Uint8Array(length);
	        FS.read(stream, buf, 0, length, 0);
	        if (opts.encoding === 'utf8') {
	          ret = UTF8ArrayToString(buf, 0);
	        } else if (opts.encoding === 'binary') {
	          ret = buf;
	        }
	        FS.close(stream);
	        return ret;
	      },
	  writeFile(path, data, opts = {}) {
	        opts.flags = opts.flags || 577;
	        var stream = FS.open(path, opts.flags, opts.mode);
	        if (typeof data == 'string') {
	          var buf = new Uint8Array(lengthBytesUTF8(data)+1);
	          var actualNumBytes = stringToUTF8Array(data, buf, 0, buf.length);
	          FS.write(stream, buf, 0, actualNumBytes, undefined, opts.canOwn);
	        } else if (ArrayBuffer.isView(data)) {
	          FS.write(stream, data, 0, data.byteLength, undefined, opts.canOwn);
	        } else {
	          throw new Error('Unsupported data type');
	        }
	        FS.close(stream);
	      },
	  cwd:() => FS.currentPath,
	  chdir(path) {
	        var lookup = FS.lookupPath(path, { follow: true });
	        if (lookup.node === null) {
	          throw new FS.ErrnoError(44);
	        }
	        if (!FS.isDir(lookup.node.mode)) {
	          throw new FS.ErrnoError(54);
	        }
	        var errCode = FS.nodePermissions(lookup.node, 'x');
	        if (errCode) {
	          throw new FS.ErrnoError(errCode);
	        }
	        FS.currentPath = lookup.path;
	      },
	  createDefaultDirectories() {
	        FS.mkdir('/tmp');
	        FS.mkdir('/home');
	        FS.mkdir('/home/web_user');
	      },
	  createDefaultDevices() {
	        // create /dev
	        FS.mkdir('/dev');
	        // setup /dev/null
	        FS.registerDevice(FS.makedev(1, 3), {
	          read: () => 0,
	          write: (stream, buffer, offset, length, pos) => length,
	        });
	        FS.mkdev('/dev/null', FS.makedev(1, 3));
	        // setup /dev/tty and /dev/tty1
	        // stderr needs to print output using err() rather than out()
	        // so we register a second tty just for it.
	        TTY.register(FS.makedev(5, 0), TTY.default_tty_ops);
	        TTY.register(FS.makedev(6, 0), TTY.default_tty1_ops);
	        FS.mkdev('/dev/tty', FS.makedev(5, 0));
	        FS.mkdev('/dev/tty1', FS.makedev(6, 0));
	        // setup /dev/[u]random
	        // use a buffer to avoid overhead of individual crypto calls per byte
	        var randomBuffer = new Uint8Array(1024), randomLeft = 0;
	        var randomByte = () => {
	          if (randomLeft === 0) {
	            randomLeft = randomFill(randomBuffer).byteLength;
	          }
	          return randomBuffer[--randomLeft];
	        };
	        FS.createDevice('/dev', 'random', randomByte);
	        FS.createDevice('/dev', 'urandom', randomByte);
	        // we're not going to emulate the actual shm device,
	        // just create the tmp dirs that reside in it commonly
	        FS.mkdir('/dev/shm');
	        FS.mkdir('/dev/shm/tmp');
	      },
	  createSpecialDirectories() {
	        // create /proc/self/fd which allows /proc/self/fd/6 => readlink gives the
	        // name of the stream for fd 6 (see test_unistd_ttyname)
	        FS.mkdir('/proc');
	        var proc_self = FS.mkdir('/proc/self');
	        FS.mkdir('/proc/self/fd');
	        FS.mount({
	          mount() {
	            var node = FS.createNode(proc_self, 'fd', 16384 | 511 /* 0777 */, 73);
	            node.node_ops = {
	              lookup(parent, name) {
	                var fd = +name;
	                var stream = FS.getStreamChecked(fd);
	                var ret = {
	                  parent: null,
	                  mount: { mountpoint: 'fake' },
	                  node_ops: { readlink: () => stream.path },
	                };
	                ret.parent = ret; // make it look like a simple root node
	                return ret;
	              }
	            };
	            return node;
	          }
	        }, {}, '/proc/self/fd');
	      },
	  createStandardStreams() {
	        // TODO deprecate the old functionality of a single
	        // input / output callback and that utilizes FS.createDevice
	        // and instead require a unique set of stream ops
	  
	        // by default, we symlink the standard streams to the
	        // default tty devices. however, if the standard streams
	        // have been overwritten we create a unique device for
	        // them instead.
	        if (Module['stdin']) {
	          FS.createDevice('/dev', 'stdin', Module['stdin']);
	        } else {
	          FS.symlink('/dev/tty', '/dev/stdin');
	        }
	        if (Module['stdout']) {
	          FS.createDevice('/dev', 'stdout', null, Module['stdout']);
	        } else {
	          FS.symlink('/dev/tty', '/dev/stdout');
	        }
	        if (Module['stderr']) {
	          FS.createDevice('/dev', 'stderr', null, Module['stderr']);
	        } else {
	          FS.symlink('/dev/tty1', '/dev/stderr');
	        }
	  
	        // open default streams for the stdin, stdout and stderr devices
	        FS.open('/dev/stdin', 0);
	        FS.open('/dev/stdout', 1);
	        FS.open('/dev/stderr', 1);
	      },
	  staticInit() {
	        // Some errors may happen quite a bit, to avoid overhead we reuse them (and suffer a lack of stack info)
	        [44].forEach((code) => {
	          FS.genericErrors[code] = new FS.ErrnoError(code);
	          FS.genericErrors[code].stack = '<generic error, no stack>';
	        });
	  
	        FS.nameTable = new Array(4096);
	  
	        FS.mount(MEMFS, {}, '/');
	  
	        FS.createDefaultDirectories();
	        FS.createDefaultDevices();
	        FS.createSpecialDirectories();
	  
	        FS.filesystems = {
	          'MEMFS': MEMFS,
	        };
	      },
	  init(input, output, error) {
	        FS.init.initialized = true;
	  
	        // Allow Module.stdin etc. to provide defaults, if none explicitly passed to us here
	        Module['stdin'] = input || Module['stdin'];
	        Module['stdout'] = output || Module['stdout'];
	        Module['stderr'] = error || Module['stderr'];
	  
	        FS.createStandardStreams();
	      },
	  quit() {
	        FS.init.initialized = false;
	        // force-flush all streams, so we get musl std streams printed out
	        _fflush(0);
	        // close all of our streams
	        for (var i = 0; i < FS.streams.length; i++) {
	          var stream = FS.streams[i];
	          if (!stream) {
	            continue;
	          }
	          FS.close(stream);
	        }
	      },
	  findObject(path, dontResolveLastLink) {
	        var ret = FS.analyzePath(path, dontResolveLastLink);
	        if (!ret.exists) {
	          return null;
	        }
	        return ret.object;
	      },
	  analyzePath(path, dontResolveLastLink) {
	        // operate from within the context of the symlink's target
	        try {
	          var lookup = FS.lookupPath(path, { follow: !dontResolveLastLink });
	          path = lookup.path;
	        } catch (e) {
	        }
	        var ret = {
	          isRoot: false, exists: false, error: 0, name: null, path: null, object: null,
	          parentExists: false, parentPath: null, parentObject: null
	        };
	        try {
	          var lookup = FS.lookupPath(path, { parent: true });
	          ret.parentExists = true;
	          ret.parentPath = lookup.path;
	          ret.parentObject = lookup.node;
	          ret.name = PATH.basename(path);
	          lookup = FS.lookupPath(path, { follow: !dontResolveLastLink });
	          ret.exists = true;
	          ret.path = lookup.path;
	          ret.object = lookup.node;
	          ret.name = lookup.node.name;
	          ret.isRoot = lookup.path === '/';
	        } catch (e) {
	          ret.error = e.errno;
	        }        return ret;
	      },
	  createPath(parent, path, canRead, canWrite) {
	        parent = typeof parent == 'string' ? parent : FS.getPath(parent);
	        var parts = path.split('/').reverse();
	        while (parts.length) {
	          var part = parts.pop();
	          if (!part) continue;
	          var current = PATH.join2(parent, part);
	          try {
	            FS.mkdir(current);
	          } catch (e) {
	            // ignore EEXIST
	          }
	          parent = current;
	        }
	        return current;
	      },
	  createFile(parent, name, properties, canRead, canWrite) {
	        var path = PATH.join2(typeof parent == 'string' ? parent : FS.getPath(parent), name);
	        var mode = FS_getMode(canRead, canWrite);
	        return FS.create(path, mode);
	      },
	  createDataFile(parent, name, data, canRead, canWrite, canOwn) {
	        var path = name;
	        if (parent) {
	          parent = typeof parent == 'string' ? parent : FS.getPath(parent);
	          path = name ? PATH.join2(parent, name) : parent;
	        }
	        var mode = FS_getMode(canRead, canWrite);
	        var node = FS.create(path, mode);
	        if (data) {
	          if (typeof data == 'string') {
	            var arr = new Array(data.length);
	            for (var i = 0, len = data.length; i < len; ++i) arr[i] = data.charCodeAt(i);
	            data = arr;
	          }
	          // make sure we can write to the file
	          FS.chmod(node, mode | 146);
	          var stream = FS.open(node, 577);
	          FS.write(stream, data, 0, data.length, 0, canOwn);
	          FS.close(stream);
	          FS.chmod(node, mode);
	        }
	      },
	  createDevice(parent, name, input, output) {
	        var path = PATH.join2(typeof parent == 'string' ? parent : FS.getPath(parent), name);
	        var mode = FS_getMode(!!input, !!output);
	        if (!FS.createDevice.major) FS.createDevice.major = 64;
	        var dev = FS.makedev(FS.createDevice.major++, 0);
	        // Create a fake device that a set of stream ops to emulate
	        // the old behavior.
	        FS.registerDevice(dev, {
	          open(stream) {
	            stream.seekable = false;
	          },
	          close(stream) {
	            // flush any pending line data
	            if (output?.buffer?.length) {
	              output(10);
	            }
	          },
	          read(stream, buffer, offset, length, pos /* ignored */) {
	            var bytesRead = 0;
	            for (var i = 0; i < length; i++) {
	              var result;
	              try {
	                result = input();
	              } catch (e) {
	                throw new FS.ErrnoError(29);
	              }
	              if (result === undefined && bytesRead === 0) {
	                throw new FS.ErrnoError(6);
	              }
	              if (result === null || result === undefined) break;
	              bytesRead++;
	              buffer[offset+i] = result;
	            }
	            if (bytesRead) {
	              stream.node.timestamp = Date.now();
	            }
	            return bytesRead;
	          },
	          write(stream, buffer, offset, length, pos) {
	            for (var i = 0; i < length; i++) {
	              try {
	                output(buffer[offset+i]);
	              } catch (e) {
	                throw new FS.ErrnoError(29);
	              }
	            }
	            if (length) {
	              stream.node.timestamp = Date.now();
	            }
	            return i;
	          }
	        });
	        return FS.mkdev(path, mode, dev);
	      },
	  forceLoadFile(obj) {
	        if (obj.isDevice || obj.isFolder || obj.link || obj.contents) return true;
	        if (typeof XMLHttpRequest != 'undefined') {
	          throw new Error("Lazy loading should have been performed (contents set) in createLazyFile, but it was not. Lazy loading only works in web workers. Use --embed-file or --preload-file in emcc on the main thread.");
	        } else if (read_) {
	          // Command-line.
	          try {
	            // WARNING: Can't read binary files in V8's d8 or tracemonkey's js, as
	            //          read() will try to parse UTF8.
	            obj.contents = intArrayFromString(read_(obj.url), true);
	            obj.usedBytes = obj.contents.length;
	          } catch (e) {
	            throw new FS.ErrnoError(29);
	          }
	        } else {
	          throw new Error('Cannot load without read() or XMLHttpRequest.');
	        }
	      },
	  createLazyFile(parent, name, url, canRead, canWrite) {
	        // Lazy chunked Uint8Array (implements get and length from Uint8Array).
	        // Actual getting is abstracted away for eventual reuse.
	        class LazyUint8Array {
	          constructor() {
	            this.lengthKnown = false;
	            this.chunks = []; // Loaded chunks. Index is the chunk number
	          }
	          get(idx) {
	            if (idx > this.length-1 || idx < 0) {
	              return undefined;
	            }
	            var chunkOffset = idx % this.chunkSize;
	            var chunkNum = (idx / this.chunkSize)|0;
	            return this.getter(chunkNum)[chunkOffset];
	          }
	          setDataGetter(getter) {
	            this.getter = getter;
	          }
	          cacheLength() {
	            // Find length
	            var xhr = new XMLHttpRequest();
	            xhr.open('HEAD', url, false);
	            xhr.send(null);
	            if (!(xhr.status >= 200 && xhr.status < 300 || xhr.status === 304)) throw new Error("Couldn't load " + url + ". Status: " + xhr.status);
	            var datalength = Number(xhr.getResponseHeader("Content-length"));
	            var header;
	            var hasByteServing = (header = xhr.getResponseHeader("Accept-Ranges")) && header === "bytes";
	            var usesGzip = (header = xhr.getResponseHeader("Content-Encoding")) && header === "gzip";
	  
	            var chunkSize = 1024*1024; // Chunk size in bytes
	  
	            if (!hasByteServing) chunkSize = datalength;
	  
	            // Function to get a range from the remote URL.
	            var doXHR = (from, to) => {
	              if (from > to) throw new Error("invalid range (" + from + ", " + to + ") or no bytes requested!");
	              if (to > datalength-1) throw new Error("only " + datalength + " bytes available! programmer error!");
	  
	              // TODO: Use mozResponseArrayBuffer, responseStream, etc. if available.
	              var xhr = new XMLHttpRequest();
	              xhr.open('GET', url, false);
	              if (datalength !== chunkSize) xhr.setRequestHeader("Range", "bytes=" + from + "-" + to);
	  
	              // Some hints to the browser that we want binary data.
	              xhr.responseType = 'arraybuffer';
	              if (xhr.overrideMimeType) {
	                xhr.overrideMimeType('text/plain; charset=x-user-defined');
	              }
	  
	              xhr.send(null);
	              if (!(xhr.status >= 200 && xhr.status < 300 || xhr.status === 304)) throw new Error("Couldn't load " + url + ". Status: " + xhr.status);
	              if (xhr.response !== undefined) {
	                return new Uint8Array(/** @type{Array<number>} */(xhr.response || []));
	              }
	              return intArrayFromString(xhr.responseText || '', true);
	            };
	            var lazyArray = this;
	            lazyArray.setDataGetter((chunkNum) => {
	              var start = chunkNum * chunkSize;
	              var end = (chunkNum+1) * chunkSize - 1; // including this byte
	              end = Math.min(end, datalength-1); // if datalength-1 is selected, this is the last block
	              if (typeof lazyArray.chunks[chunkNum] == 'undefined') {
	                lazyArray.chunks[chunkNum] = doXHR(start, end);
	              }
	              if (typeof lazyArray.chunks[chunkNum] == 'undefined') throw new Error('doXHR failed!');
	              return lazyArray.chunks[chunkNum];
	            });
	  
	            if (usesGzip || !datalength) {
	              // if the server uses gzip or doesn't supply the length, we have to download the whole file to get the (uncompressed) length
	              chunkSize = datalength = 1; // this will force getter(0)/doXHR do download the whole file
	              datalength = this.getter(0).length;
	              chunkSize = datalength;
	              out("LazyFiles on gzip forces download of the whole file when length is accessed");
	            }
	  
	            this._length = datalength;
	            this._chunkSize = chunkSize;
	            this.lengthKnown = true;
	          }
	          get length() {
	            if (!this.lengthKnown) {
	              this.cacheLength();
	            }
	            return this._length;
	          }
	          get chunkSize() {
	            if (!this.lengthKnown) {
	              this.cacheLength();
	            }
	            return this._chunkSize;
	          }
	        }
	  
	        if (typeof XMLHttpRequest != 'undefined') {
	          if (!ENVIRONMENT_IS_WORKER) throw 'Cannot do synchronous binary XHRs outside webworkers in modern browsers. Use --embed-file or --preload-file in emcc';
	          var lazyArray = new LazyUint8Array();
	          var properties = { isDevice: false, contents: lazyArray };
	        } else {
	          var properties = { isDevice: false, url: url };
	        }
	  
	        var node = FS.createFile(parent, name, properties, canRead, canWrite);
	        // This is a total hack, but I want to get this lazy file code out of the
	        // core of MEMFS. If we want to keep this lazy file concept I feel it should
	        // be its own thin LAZYFS proxying calls to MEMFS.
	        if (properties.contents) {
	          node.contents = properties.contents;
	        } else if (properties.url) {
	          node.contents = null;
	          node.url = properties.url;
	        }
	        // Add a function that defers querying the file size until it is asked the first time.
	        Object.defineProperties(node, {
	          usedBytes: {
	            get: function() { return this.contents.length; }
	          }
	        });
	        // override each stream op with one that tries to force load the lazy file first
	        var stream_ops = {};
	        var keys = Object.keys(node.stream_ops);
	        keys.forEach((key) => {
	          var fn = node.stream_ops[key];
	          stream_ops[key] = (...args) => {
	            FS.forceLoadFile(node);
	            return fn(...args);
	          };
	        });
	        function writeChunks(stream, buffer, offset, length, position) {
	          var contents = stream.node.contents;
	          if (position >= contents.length)
	            return 0;
	          var size = Math.min(contents.length - position, length);
	          if (contents.slice) { // normal array
	            for (var i = 0; i < size; i++) {
	              buffer[offset + i] = contents[position + i];
	            }
	          } else {
	            for (var i = 0; i < size; i++) { // LazyUint8Array from sync binary XHR
	              buffer[offset + i] = contents.get(position + i);
	            }
	          }
	          return size;
	        }
	        // use a custom read function
	        stream_ops.read = (stream, buffer, offset, length, position) => {
	          FS.forceLoadFile(node);
	          return writeChunks(stream, buffer, offset, length, position)
	        };
	        // use a custom mmap function
	        stream_ops.mmap = (stream, length, position, prot, flags) => {
	          FS.forceLoadFile(node);
	          var ptr = mmapAlloc(length);
	          if (!ptr) {
	            throw new FS.ErrnoError(48);
	          }
	          writeChunks(stream, HEAP8, ptr, length, position);
	          return { ptr, allocated: true };
	        };
	        node.stream_ops = stream_ops;
	        return node;
	      },
	  };
	  
	  var SYSCALLS = {
	  DEFAULT_POLLMASK:5,
	  calculateAt(dirfd, path, allowEmpty) {
	        if (PATH.isAbs(path)) {
	          return path;
	        }
	        // relative path
	        var dir;
	        if (dirfd === -100) {
	          dir = FS.cwd();
	        } else {
	          var dirstream = SYSCALLS.getStreamFromFD(dirfd);
	          dir = dirstream.path;
	        }
	        if (path.length == 0) {
	          if (!allowEmpty) {
	            throw new FS.ErrnoError(44);          }
	          return dir;
	        }
	        return PATH.join2(dir, path);
	      },
	  doStat(func, path, buf) {
	        var stat = func(path);
	        HEAP32[((buf)>>2)] = stat.dev;
	        HEAP32[(((buf)+(4))>>2)] = stat.mode;
	        HEAPU32[(((buf)+(8))>>2)] = stat.nlink;
	        HEAP32[(((buf)+(12))>>2)] = stat.uid;
	        HEAP32[(((buf)+(16))>>2)] = stat.gid;
	        HEAP32[(((buf)+(20))>>2)] = stat.rdev;
	        HEAP64[(((buf)+(24))>>3)] = BigInt(stat.size);
	        HEAP32[(((buf)+(32))>>2)] = 4096;
	        HEAP32[(((buf)+(36))>>2)] = stat.blocks;
	        var atime = stat.atime.getTime();
	        var mtime = stat.mtime.getTime();
	        var ctime = stat.ctime.getTime();
	        HEAP64[(((buf)+(40))>>3)] = BigInt(Math.floor(atime / 1000));
	        HEAPU32[(((buf)+(48))>>2)] = (atime % 1000) * 1000;
	        HEAP64[(((buf)+(56))>>3)] = BigInt(Math.floor(mtime / 1000));
	        HEAPU32[(((buf)+(64))>>2)] = (mtime % 1000) * 1000;
	        HEAP64[(((buf)+(72))>>3)] = BigInt(Math.floor(ctime / 1000));
	        HEAPU32[(((buf)+(80))>>2)] = (ctime % 1000) * 1000;
	        HEAP64[(((buf)+(88))>>3)] = BigInt(stat.ino);
	        return 0;
	      },
	  doMsync(addr, stream, len, flags, offset) {
	        if (!FS.isFile(stream.node.mode)) {
	          throw new FS.ErrnoError(43);
	        }
	        if (flags & 2) {
	          // MAP_PRIVATE calls need not to be synced back to underlying fs
	          return 0;
	        }
	        var buffer = HEAPU8.slice(addr, addr + len);
	        FS.msync(stream, buffer, offset, len, flags);
	      },
	  varargs:undefined,
	  get() {
	        // the `+` prepended here is necessary to convince the JSCompiler that varargs is indeed a number.
	        var ret = HEAP32[((+SYSCALLS.varargs)>>2)];
	        SYSCALLS.varargs += 4;
	        return ret;
	      },
	  getp() { return SYSCALLS.get() },
	  getStr(ptr) {
	        var ret = UTF8ToString(ptr);
	        return ret;
	      },
	  getStreamFromFD(fd) {
	        var stream = FS.getStreamChecked(fd);
	        return stream;
	      },
	  };
	  function ___syscall_chdir(path) {
	  try {
	  
	      path = SYSCALLS.getStr(path);
	      FS.chdir(path);
	      return 0;
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return -e.errno;
	  }
	  }

	  function ___syscall_chmod(path, mode) {
	  try {
	  
	      path = SYSCALLS.getStr(path);
	      FS.chmod(path, mode);
	      return 0;
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return -e.errno;
	  }
	  }

	  var SOCKFS = {
	  mount(mount) {
	        // If Module['websocket'] has already been defined (e.g. for configuring
	        // the subprotocol/url) use that, if not initialise it to a new object.
	        Module['websocket'] = (Module['websocket'] &&
	                               ('object' === typeof Module['websocket'])) ? Module['websocket'] : {};
	  
	        // Add the Event registration mechanism to the exported websocket configuration
	        // object so we can register network callbacks from native JavaScript too.
	        // For more documentation see system/include/emscripten/emscripten.h
	        Module['websocket']._callbacks = {};
	        Module['websocket']['on'] = /** @this{Object} */ function(event, callback) {
	          if ('function' === typeof callback) {
	            this._callbacks[event] = callback;
	          }
	          return this;
	        };
	  
	        Module['websocket'].emit = /** @this{Object} */ function(event, param) {
	          if ('function' === typeof this._callbacks[event]) {
	            this._callbacks[event].call(this, param);
	          }
	        };
	  
	        // If debug is enabled register simple default logging callbacks for each Event.
	  
	        return FS.createNode(null, '/', 16384 | 511 /* 0777 */, 0);
	      },
	  createSocket(family, type, protocol) {
	        type &= -526337; // Some applications may pass it; it makes no sense for a single process.
	        var streaming = type == 1;
	        if (streaming && protocol && protocol != 6) {
	          throw new FS.ErrnoError(66); // if SOCK_STREAM, must be tcp or 0.
	        }
	  
	        // create our internal socket structure
	        var sock = {
	          family,
	          type,
	          protocol,
	          server: null,
	          error: null, // Used in getsockopt for SOL_SOCKET/SO_ERROR test
	          peers: {},
	          pending: [],
	          recv_queue: [],
	          sock_ops: SOCKFS.websocket_sock_ops
	        };
	  
	        // create the filesystem node to store the socket structure
	        var name = SOCKFS.nextname();
	        var node = FS.createNode(SOCKFS.root, name, 49152, 0);
	        node.sock = sock;
	  
	        // and the wrapping stream that enables library functions such
	        // as read and write to indirectly interact with the socket
	        var stream = FS.createStream({
	          path: name,
	          node,
	          flags: 2,
	          seekable: false,
	          stream_ops: SOCKFS.stream_ops
	        });
	  
	        // map the new stream to the socket structure (sockets have a 1:1
	        // relationship with a stream)
	        sock.stream = stream;
	  
	        return sock;
	      },
	  getSocket(fd) {
	        var stream = FS.getStream(fd);
	        if (!stream || !FS.isSocket(stream.node.mode)) {
	          return null;
	        }
	        return stream.node.sock;
	      },
	  stream_ops:{
	  poll(stream) {
	          var sock = stream.node.sock;
	          return sock.sock_ops.poll(sock);
	        },
	  ioctl(stream, request, varargs) {
	          var sock = stream.node.sock;
	          return sock.sock_ops.ioctl(sock, request, varargs);
	        },
	  read(stream, buffer, offset, length, position /* ignored */) {
	          var sock = stream.node.sock;
	          var msg = sock.sock_ops.recvmsg(sock, length);
	          if (!msg) {
	            // socket is closed
	            return 0;
	          }
	          buffer.set(msg.buffer, offset);
	          return msg.buffer.length;
	        },
	  write(stream, buffer, offset, length, position /* ignored */) {
	          var sock = stream.node.sock;
	          return sock.sock_ops.sendmsg(sock, buffer, offset, length);
	        },
	  close(stream) {
	          var sock = stream.node.sock;
	          sock.sock_ops.close(sock);
	        },
	  },
	  nextname() {
	        if (!SOCKFS.nextname.current) {
	          SOCKFS.nextname.current = 0;
	        }
	        return 'socket[' + (SOCKFS.nextname.current++) + ']';
	      },
	  websocket_sock_ops:{
	  createPeer(sock, addr, port) {
	          var ws;
	  
	          if (typeof addr == 'object') {
	            ws = addr;
	            addr = null;
	            port = null;
	          }
	  
	          if (ws) {
	            // for sockets that've already connected (e.g. we're the server)
	            // we can inspect the _socket property for the address
	            if (ws._socket) {
	              addr = ws._socket.remoteAddress;
	              port = ws._socket.remotePort;
	            }
	            // if we're just now initializing a connection to the remote,
	            // inspect the url property
	            else {
	              var result = /ws[s]?:\/\/([^:]+):(\d+)/.exec(ws.url);
	              if (!result) {
	                throw new Error('WebSocket URL must be in the format ws(s)://address:port');
	              }
	              addr = result[1];
	              port = parseInt(result[2], 10);
	            }
	          } else {
	            // create the actual websocket object and connect
	            try {
	              // runtimeConfig gets set to true if WebSocket runtime configuration is available.
	              var runtimeConfig = (Module['websocket'] && ('object' === typeof Module['websocket']));
	  
	              // The default value is 'ws://' the replace is needed because the compiler replaces '//' comments with '#'
	              // comments without checking context, so we'd end up with ws:#, the replace swaps the '#' for '//' again.
	              var url = 'ws:#'.replace('#', '//');
	  
	              if (runtimeConfig) {
	                if ('string' === typeof Module['websocket']['url']) {
	                  url = Module['websocket']['url']; // Fetch runtime WebSocket URL config.
	                }
	              }
	  
	              if (url === 'ws://' || url === 'wss://') { // Is the supplied URL config just a prefix, if so complete it.
	                var parts = addr.split('/');
	                url = url + parts[0] + ":" + port + "/" + parts.slice(1).join('/');
	              }
	  
	              // Make the WebSocket subprotocol (Sec-WebSocket-Protocol) default to binary if no configuration is set.
	              var subProtocols = 'binary'; // The default value is 'binary'
	  
	              if (runtimeConfig) {
	                if ('string' === typeof Module['websocket']['subprotocol']) {
	                  subProtocols = Module['websocket']['subprotocol']; // Fetch runtime WebSocket subprotocol config.
	                }
	              }
	  
	              // The default WebSocket options
	              var opts = undefined;
	  
	              if (subProtocols !== 'null') {
	                // The regex trims the string (removes spaces at the beginning and end, then splits the string by
	                // <any space>,<any space> into an Array. Whitespace removal is important for Websockify and ws.
	                subProtocols = subProtocols.replace(/^ +| +$/g,"").split(/ *, */);
	  
	                opts = subProtocols;
	              }
	  
	              // some webservers (azure) does not support subprotocol header
	              if (runtimeConfig && null === Module['websocket']['subprotocol']) {
	                subProtocols = 'null';
	                opts = undefined;
	              }
	  
	              // If node we use the ws library.
	              var WebSocketConstructor;
	              if (ENVIRONMENT_IS_NODE) {
	                WebSocketConstructor = /** @type{(typeof WebSocket)} */(require('ws'));
	              } else
	              {
	                WebSocketConstructor = WebSocket;
	              }
	              ws = new WebSocketConstructor(url, opts);
	              ws.binaryType = 'arraybuffer';
	            } catch (e) {
	              throw new FS.ErrnoError(23);
	            }
	          }
	  
	          var peer = {
	            addr,
	            port,
	            socket: ws,
	            dgram_send_queue: []
	          };
	  
	          SOCKFS.websocket_sock_ops.addPeer(sock, peer);
	          SOCKFS.websocket_sock_ops.handlePeerEvents(sock, peer);
	  
	          // if this is a bound dgram socket, send the port number first to allow
	          // us to override the ephemeral port reported to us by remotePort on the
	          // remote end.
	          if (sock.type === 2 && typeof sock.sport != 'undefined') {
	            peer.dgram_send_queue.push(new Uint8Array([
	                255, 255, 255, 255,
	                'p'.charCodeAt(0), 'o'.charCodeAt(0), 'r'.charCodeAt(0), 't'.charCodeAt(0),
	                ((sock.sport & 0xff00) >> 8) , (sock.sport & 0xff)
	            ]));
	          }
	  
	          return peer;
	        },
	  getPeer(sock, addr, port) {
	          return sock.peers[addr + ':' + port];
	        },
	  addPeer(sock, peer) {
	          sock.peers[peer.addr + ':' + peer.port] = peer;
	        },
	  removePeer(sock, peer) {
	          delete sock.peers[peer.addr + ':' + peer.port];
	        },
	  handlePeerEvents(sock, peer) {
	          var first = true;
	  
	          var handleOpen = function () {
	  
	            Module['websocket'].emit('open', sock.stream.fd);
	  
	            try {
	              var queued = peer.dgram_send_queue.shift();
	              while (queued) {
	                peer.socket.send(queued);
	                queued = peer.dgram_send_queue.shift();
	              }
	            } catch (e) {
	              // not much we can do here in the way of proper error handling as we've already
	              // lied and said this data was sent. shut it down.
	              peer.socket.close();
	            }
	          };
	  
	          function handleMessage(data) {
	            if (typeof data == 'string') {
	              var encoder = new TextEncoder(); // should be utf-8
	              data = encoder.encode(data); // make a typed array from the string
	            } else {
	              assert(data.byteLength !== undefined); // must receive an ArrayBuffer
	              if (data.byteLength == 0) {
	                // An empty ArrayBuffer will emit a pseudo disconnect event
	                // as recv/recvmsg will return zero which indicates that a socket
	                // has performed a shutdown although the connection has not been disconnected yet.
	                return;
	              }
	              data = new Uint8Array(data); // make a typed array view on the array buffer
	            }
	  
	            // if this is the port message, override the peer's port with it
	            var wasfirst = first;
	            first = false;
	            if (wasfirst &&
	                data.length === 10 &&
	                data[0] === 255 && data[1] === 255 && data[2] === 255 && data[3] === 255 &&
	                data[4] === 'p'.charCodeAt(0) && data[5] === 'o'.charCodeAt(0) && data[6] === 'r'.charCodeAt(0) && data[7] === 't'.charCodeAt(0)) {
	              // update the peer's port and it's key in the peer map
	              var newport = ((data[8] << 8) | data[9]);
	              SOCKFS.websocket_sock_ops.removePeer(sock, peer);
	              peer.port = newport;
	              SOCKFS.websocket_sock_ops.addPeer(sock, peer);
	              return;
	            }
	  
	            sock.recv_queue.push({ addr: peer.addr, port: peer.port, data: data });
	            Module['websocket'].emit('message', sock.stream.fd);
	          }  
	          if (ENVIRONMENT_IS_NODE) {
	            peer.socket.on('open', handleOpen);
	            peer.socket.on('message', function(data, isBinary) {
	              if (!isBinary) {
	                return;
	              }
	              handleMessage((new Uint8Array(data)).buffer); // copy from node Buffer -> ArrayBuffer
	            });
	            peer.socket.on('close', function() {
	              Module['websocket'].emit('close', sock.stream.fd);
	            });
	            peer.socket.on('error', function(error) {
	              // Although the ws library may pass errors that may be more descriptive than
	              // ECONNREFUSED they are not necessarily the expected error code e.g.
	              // ENOTFOUND on getaddrinfo seems to be node.js specific, so using ECONNREFUSED
	              // is still probably the most useful thing to do.
	              sock.error = 14; // Used in getsockopt for SOL_SOCKET/SO_ERROR test.
	              Module['websocket'].emit('error', [sock.stream.fd, sock.error, 'ECONNREFUSED: Connection refused']);
	              // don't throw
	            });
	          } else {
	            peer.socket.onopen = handleOpen;
	            peer.socket.onclose = function() {
	              Module['websocket'].emit('close', sock.stream.fd);
	            };
	            peer.socket.onmessage = function peer_socket_onmessage(event) {
	              handleMessage(event.data);
	            };
	            peer.socket.onerror = function(error) {
	              // The WebSocket spec only allows a 'simple event' to be thrown on error,
	              // so we only really know as much as ECONNREFUSED.
	              sock.error = 14; // Used in getsockopt for SOL_SOCKET/SO_ERROR test.
	              Module['websocket'].emit('error', [sock.stream.fd, sock.error, 'ECONNREFUSED: Connection refused']);
	            };
	          }
	        },
	  poll(sock) {
	          if (sock.type === 1 && sock.server) {
	            // listen sockets should only say they're available for reading
	            // if there are pending clients.
	            return sock.pending.length ? (64 | 1) : 0;
	          }
	  
	          var mask = 0;
	          var dest = sock.type === 1 ?  // we only care about the socket state for connection-based sockets
	            SOCKFS.websocket_sock_ops.getPeer(sock, sock.daddr, sock.dport) :
	            null;
	  
	          if (sock.recv_queue.length ||
	              !dest ||  // connection-less sockets are always ready to read
	              (dest && dest.socket.readyState === dest.socket.CLOSING) ||
	              (dest && dest.socket.readyState === dest.socket.CLOSED)) {  // let recv return 0 once closed
	            mask |= (64 | 1);
	          }
	  
	          if (!dest ||  // connection-less sockets are always ready to write
	              (dest && dest.socket.readyState === dest.socket.OPEN)) {
	            mask |= 4;
	          }
	  
	          if ((dest && dest.socket.readyState === dest.socket.CLOSING) ||
	              (dest && dest.socket.readyState === dest.socket.CLOSED)) {
	            mask |= 16;
	          }
	  
	          return mask;
	        },
	  ioctl(sock, request, arg) {
	          switch (request) {
	            case 21531:
	              var bytes = 0;
	              if (sock.recv_queue.length) {
	                bytes = sock.recv_queue[0].data.length;
	              }
	              HEAP32[((arg)>>2)] = bytes;
	              return 0;
	            default:
	              return 28;
	          }
	        },
	  close(sock) {
	          // if we've spawned a listen server, close it
	          if (sock.server) {
	            try {
	              sock.server.close();
	            } catch (e) {
	            }
	            sock.server = null;
	          }
	          // close any peer connections
	          var peers = Object.keys(sock.peers);
	          for (var i = 0; i < peers.length; i++) {
	            var peer = sock.peers[peers[i]];
	            try {
	              peer.socket.close();
	            } catch (e) {
	            }
	            SOCKFS.websocket_sock_ops.removePeer(sock, peer);
	          }
	          return 0;
	        },
	  bind(sock, addr, port) {
	          if (typeof sock.saddr != 'undefined' || typeof sock.sport != 'undefined') {
	            throw new FS.ErrnoError(28);  // already bound
	          }
	          sock.saddr = addr;
	          sock.sport = port;
	          // in order to emulate dgram sockets, we need to launch a listen server when
	          // binding on a connection-less socket
	          // note: this is only required on the server side
	          if (sock.type === 2) {
	            // close the existing server if it exists
	            if (sock.server) {
	              sock.server.close();
	              sock.server = null;
	            }
	            // swallow error operation not supported error that occurs when binding in the
	            // browser where this isn't supported
	            try {
	              sock.sock_ops.listen(sock, 0);
	            } catch (e) {
	              if (!(e.name === 'ErrnoError')) throw e;
	              if (e.errno !== 138) throw e;
	            }
	          }
	        },
	  connect(sock, addr, port) {
	          if (sock.server) {
	            throw new FS.ErrnoError(138);
	          }
	  
	          // TODO autobind
	          // if (!sock.addr && sock.type == 2) {
	          // }
	  
	          // early out if we're already connected / in the middle of connecting
	          if (typeof sock.daddr != 'undefined' && typeof sock.dport != 'undefined') {
	            var dest = SOCKFS.websocket_sock_ops.getPeer(sock, sock.daddr, sock.dport);
	            if (dest) {
	              if (dest.socket.readyState === dest.socket.CONNECTING) {
	                throw new FS.ErrnoError(7);
	              } else {
	                throw new FS.ErrnoError(30);
	              }
	            }
	          }
	  
	          // add the socket to our peer list and set our
	          // destination address / port to match
	          var peer = SOCKFS.websocket_sock_ops.createPeer(sock, addr, port);
	          sock.daddr = peer.addr;
	          sock.dport = peer.port;
	  
	          // always "fail" in non-blocking mode
	          throw new FS.ErrnoError(26);
	        },
	  listen(sock, backlog) {
	          if (!ENVIRONMENT_IS_NODE) {
	            throw new FS.ErrnoError(138);
	          }
	          if (sock.server) {
	             throw new FS.ErrnoError(28);  // already listening
	          }
	          var WebSocketServer = require('ws').Server;
	          var host = sock.saddr;
	          sock.server = new WebSocketServer({
	            host,
	            port: sock.sport
	            // TODO support backlog
	          });
	          Module['websocket'].emit('listen', sock.stream.fd); // Send Event with listen fd.
	  
	          sock.server.on('connection', function(ws) {
	            if (sock.type === 1) {
	              var newsock = SOCKFS.createSocket(sock.family, sock.type, sock.protocol);
	  
	              // create a peer on the new socket
	              var peer = SOCKFS.websocket_sock_ops.createPeer(newsock, ws);
	              newsock.daddr = peer.addr;
	              newsock.dport = peer.port;
	  
	              // push to queue for accept to pick up
	              sock.pending.push(newsock);
	              Module['websocket'].emit('connection', newsock.stream.fd);
	            } else {
	              // create a peer on the listen socket so calling sendto
	              // with the listen socket and an address will resolve
	              // to the correct client
	              SOCKFS.websocket_sock_ops.createPeer(sock, ws);
	              Module['websocket'].emit('connection', sock.stream.fd);
	            }
	          });
	          sock.server.on('close', function() {
	            Module['websocket'].emit('close', sock.stream.fd);
	            sock.server = null;
	          });
	          sock.server.on('error', function(error) {
	            // Although the ws library may pass errors that may be more descriptive than
	            // ECONNREFUSED they are not necessarily the expected error code e.g.
	            // ENOTFOUND on getaddrinfo seems to be node.js specific, so using EHOSTUNREACH
	            // is still probably the most useful thing to do. This error shouldn't
	            // occur in a well written app as errors should get trapped in the compiled
	            // app's own getaddrinfo call.
	            sock.error = 23; // Used in getsockopt for SOL_SOCKET/SO_ERROR test.
	            Module['websocket'].emit('error', [sock.stream.fd, sock.error, 'EHOSTUNREACH: Host is unreachable']);
	            // don't throw
	          });
	        },
	  accept(listensock) {
	          if (!listensock.server || !listensock.pending.length) {
	            throw new FS.ErrnoError(28);
	          }
	          var newsock = listensock.pending.shift();
	          newsock.stream.flags = listensock.stream.flags;
	          return newsock;
	        },
	  getname(sock, peer) {
	          var addr, port;
	          if (peer) {
	            if (sock.daddr === undefined || sock.dport === undefined) {
	              throw new FS.ErrnoError(53);
	            }
	            addr = sock.daddr;
	            port = sock.dport;
	          } else {
	            // TODO saddr and sport will be set for bind()'d UDP sockets, but what
	            // should we be returning for TCP sockets that've been connect()'d?
	            addr = sock.saddr || 0;
	            port = sock.sport || 0;
	          }
	          return { addr, port };
	        },
	  sendmsg(sock, buffer, offset, length, addr, port) {
	          if (sock.type === 2) {
	            // connection-less sockets will honor the message address,
	            // and otherwise fall back to the bound destination address
	            if (addr === undefined || port === undefined) {
	              addr = sock.daddr;
	              port = sock.dport;
	            }
	            // if there was no address to fall back to, error out
	            if (addr === undefined || port === undefined) {
	              throw new FS.ErrnoError(17);
	            }
	          } else {
	            // connection-based sockets will only use the bound
	            addr = sock.daddr;
	            port = sock.dport;
	          }
	  
	          // find the peer for the destination address
	          var dest = SOCKFS.websocket_sock_ops.getPeer(sock, addr, port);
	  
	          // early out if not connected with a connection-based socket
	          if (sock.type === 1) {
	            if (!dest || dest.socket.readyState === dest.socket.CLOSING || dest.socket.readyState === dest.socket.CLOSED) {
	              throw new FS.ErrnoError(53);
	            } else if (dest.socket.readyState === dest.socket.CONNECTING) {
	              throw new FS.ErrnoError(6);
	            }
	          }
	  
	          // create a copy of the incoming data to send, as the WebSocket API
	          // doesn't work entirely with an ArrayBufferView, it'll just send
	          // the entire underlying buffer
	          if (ArrayBuffer.isView(buffer)) {
	            offset += buffer.byteOffset;
	            buffer = buffer.buffer;
	          }
	  
	          var data;
	            data = buffer.slice(offset, offset + length);
	  
	          // if we're emulating a connection-less dgram socket and don't have
	          // a cached connection, queue the buffer to send upon connect and
	          // lie, saying the data was sent now.
	          if (sock.type === 2) {
	            if (!dest || dest.socket.readyState !== dest.socket.OPEN) {
	              // if we're not connected, open a new connection
	              if (!dest || dest.socket.readyState === dest.socket.CLOSING || dest.socket.readyState === dest.socket.CLOSED) {
	                dest = SOCKFS.websocket_sock_ops.createPeer(sock, addr, port);
	              }
	              dest.dgram_send_queue.push(data);
	              return length;
	            }
	          }
	  
	          try {
	            // send the actual data
	            dest.socket.send(data);
	            return length;
	          } catch (e) {
	            throw new FS.ErrnoError(28);
	          }
	        },
	  recvmsg(sock, length) {
	          // http://pubs.opengroup.org/onlinepubs/7908799/xns/recvmsg.html
	          if (sock.type === 1 && sock.server) {
	            // tcp servers should not be recv()'ing on the listen socket
	            throw new FS.ErrnoError(53);
	          }
	  
	          var queued = sock.recv_queue.shift();
	          if (!queued) {
	            if (sock.type === 1) {
	              var dest = SOCKFS.websocket_sock_ops.getPeer(sock, sock.daddr, sock.dport);
	  
	              if (!dest) {
	                // if we have a destination address but are not connected, error out
	                throw new FS.ErrnoError(53);
	              }
	              if (dest.socket.readyState === dest.socket.CLOSING || dest.socket.readyState === dest.socket.CLOSED) {
	                // return null if the socket has closed
	                return null;
	              }
	              // else, our socket is in a valid state but truly has nothing available
	              throw new FS.ErrnoError(6);
	            }
	            throw new FS.ErrnoError(6);
	          }
	  
	          // queued.data will be an ArrayBuffer if it's unadulterated, but if it's
	          // requeued TCP data it'll be an ArrayBufferView
	          var queuedLength = queued.data.byteLength || queued.data.length;
	          var queuedOffset = queued.data.byteOffset || 0;
	          var queuedBuffer = queued.data.buffer || queued.data;
	          var bytesRead = Math.min(length, queuedLength);
	          var res = {
	            buffer: new Uint8Array(queuedBuffer, queuedOffset, bytesRead),
	            addr: queued.addr,
	            port: queued.port
	          };
	  
	          // push back any unread data for TCP connections
	          if (sock.type === 1 && bytesRead < queuedLength) {
	            var bytesRemaining = queuedLength - bytesRead;
	            queued.data = new Uint8Array(queuedBuffer, queuedOffset + bytesRead, bytesRemaining);
	            sock.recv_queue.unshift(queued);
	          }
	  
	          return res;
	        },
	  },
	  };
	  
	  var getSocketFromFD = (fd) => {
	      var socket = SOCKFS.getSocket(fd);
	      if (!socket) throw new FS.ErrnoError(8);
	      return socket;
	    };
	  
	  var inetNtop4 = (addr) => {
	      return (addr & 0xff) + '.' + ((addr >> 8) & 0xff) + '.' + ((addr >> 16) & 0xff) + '.' + ((addr >> 24) & 0xff)
	    };
	  
	  
	  var inetNtop6 = (ints) => {
	      //  ref:  http://www.ietf.org/rfc/rfc2373.txt - section 2.5.4
	      //  Format for IPv4 compatible and mapped  128-bit IPv6 Addresses
	      //  128-bits are split into eight 16-bit words
	      //  stored in network byte order (big-endian)
	      //  |                80 bits               | 16 |      32 bits        |
	      //  +-----------------------------------------------------------------+
	      //  |               10 bytes               |  2 |      4 bytes        |
	      //  +--------------------------------------+--------------------------+
	      //  +               5 words                |  1 |      2 words        |
	      //  +--------------------------------------+--------------------------+
	      //  |0000..............................0000|0000|    IPv4 ADDRESS     | (compatible)
	      //  +--------------------------------------+----+---------------------+
	      //  |0000..............................0000|FFFF|    IPv4 ADDRESS     | (mapped)
	      //  +--------------------------------------+----+---------------------+
	      var str = "";
	      var word = 0;
	      var longest = 0;
	      var lastzero = 0;
	      var zstart = 0;
	      var len = 0;
	      var i = 0;
	      var parts = [
	        ints[0] & 0xffff,
	        (ints[0] >> 16),
	        ints[1] & 0xffff,
	        (ints[1] >> 16),
	        ints[2] & 0xffff,
	        (ints[2] >> 16),
	        ints[3] & 0xffff,
	        (ints[3] >> 16)
	      ];
	  
	      // Handle IPv4-compatible, IPv4-mapped, loopback and any/unspecified addresses
	  
	      var hasipv4 = true;
	      var v4part = "";
	      // check if the 10 high-order bytes are all zeros (first 5 words)
	      for (i = 0; i < 5; i++) {
	        if (parts[i] !== 0) { hasipv4 = false; break; }
	      }
	  
	      if (hasipv4) {
	        // low-order 32-bits store an IPv4 address (bytes 13 to 16) (last 2 words)
	        v4part = inetNtop4(parts[6] | (parts[7] << 16));
	        // IPv4-mapped IPv6 address if 16-bit value (bytes 11 and 12) == 0xFFFF (6th word)
	        if (parts[5] === -1) {
	          str = "::ffff:";
	          str += v4part;
	          return str;
	        }
	        // IPv4-compatible IPv6 address if 16-bit value (bytes 11 and 12) == 0x0000 (6th word)
	        if (parts[5] === 0) {
	          str = "::";
	          //special case IPv6 addresses
	          if (v4part === "0.0.0.0") v4part = ""; // any/unspecified address
	          if (v4part === "0.0.0.1") v4part = "1";// loopback address
	          str += v4part;
	          return str;
	        }
	      }
	  
	      // Handle all other IPv6 addresses
	  
	      // first run to find the longest contiguous zero words
	      for (word = 0; word < 8; word++) {
	        if (parts[word] === 0) {
	          if (word - lastzero > 1) {
	            len = 0;
	          }
	          lastzero = word;
	          len++;
	        }
	        if (len > longest) {
	          longest = len;
	          zstart = word - longest + 1;
	        }
	      }
	  
	      for (word = 0; word < 8; word++) {
	        if (longest > 1) {
	          // compress contiguous zeros - to produce "::"
	          if (parts[word] === 0 && word >= zstart && word < (zstart + longest) ) {
	            if (word === zstart) {
	              str += ":";
	              if (zstart === 0) str += ":"; //leading zeros case
	            }
	            continue;
	          }
	        }
	        // converts 16-bit words from big-endian to little-endian before converting to hex string
	        str += Number(_ntohs(parts[word] & 0xffff)).toString(16);
	        str += word < 7 ? ":" : "";
	      }
	      return str;
	    };
	  
	  var readSockaddr = (sa, salen) => {
	      // family / port offsets are common to both sockaddr_in and sockaddr_in6
	      var family = HEAP16[((sa)>>1)];
	      var port = _ntohs(HEAPU16[(((sa)+(2))>>1)]);
	      var addr;
	  
	      switch (family) {
	        case 2:
	          if (salen !== 16) {
	            return { errno: 28 };
	          }
	          addr = HEAP32[(((sa)+(4))>>2)];
	          addr = inetNtop4(addr);
	          break;
	        case 10:
	          if (salen !== 28) {
	            return { errno: 28 };
	          }
	          addr = [
	            HEAP32[(((sa)+(8))>>2)],
	            HEAP32[(((sa)+(12))>>2)],
	            HEAP32[(((sa)+(16))>>2)],
	            HEAP32[(((sa)+(20))>>2)]
	          ];
	          addr = inetNtop6(addr);
	          break;
	        default:
	          return { errno: 5 };
	      }
	  
	      return { family: family, addr: addr, port: port };
	    };
	  
	  
	  var inetPton4 = (str) => {
	      var b = str.split('.');
	      for (var i = 0; i < 4; i++) {
	        var tmp = Number(b[i]);
	        if (isNaN(tmp)) return null;
	        b[i] = tmp;
	      }
	      return (b[0] | (b[1] << 8) | (b[2] << 16) | (b[3] << 24)) >>> 0;
	    };
	  
	  
	  /** @suppress {checkTypes} */
	  var jstoi_q = (str) => parseInt(str);
	  var inetPton6 = (str) => {
	      var words;
	      var w, offset, z;
	      /* http://home.deds.nl/~aeron/regex/ */
	      var valid6regx = /^((?=.*::)(?!.*::.+::)(::)?([\dA-F]{1,4}:(:|\b)|){5}|([\dA-F]{1,4}:){6})((([\dA-F]{1,4}((?!\3)::|:\b|$))|(?!\2\3)){2}|(((2[0-4]|1\d|[1-9])?\d|25[0-5])\.?\b){4})$/i;
	      var parts = [];
	      if (!valid6regx.test(str)) {
	        return null;
	      }
	      if (str === "::") {
	        return [0, 0, 0, 0, 0, 0, 0, 0];
	      }
	      // Z placeholder to keep track of zeros when splitting the string on ":"
	      if (str.startsWith("::")) {
	        str = str.replace("::", "Z:"); // leading zeros case
	      } else {
	        str = str.replace("::", ":Z:");
	      }
	  
	      if (str.indexOf(".") > 0) {
	        // parse IPv4 embedded stress
	        str = str.replace(new RegExp('[.]', 'g'), ":");
	        words = str.split(":");
	        words[words.length-4] = jstoi_q(words[words.length-4]) + jstoi_q(words[words.length-3])*256;
	        words[words.length-3] = jstoi_q(words[words.length-2]) + jstoi_q(words[words.length-1])*256;
	        words = words.slice(0, words.length-2);
	      } else {
	        words = str.split(":");
	      }
	  
	      offset = 0; z = 0;
	      for (w=0; w < words.length; w++) {
	        if (typeof words[w] == 'string') {
	          if (words[w] === 'Z') {
	            // compressed zeros - write appropriate number of zero words
	            for (z = 0; z < (8 - words.length+1); z++) {
	              parts[w+z] = 0;
	            }
	            offset = z-1;
	          } else {
	            // parse hex to field to 16-bit value and write it in network byte-order
	            parts[w+offset] = _htons(parseInt(words[w],16));
	          }
	        } else {
	          // parsed IPv4 words
	          parts[w+offset] = words[w];
	        }
	      }
	      return [
	        (parts[1] << 16) | parts[0],
	        (parts[3] << 16) | parts[2],
	        (parts[5] << 16) | parts[4],
	        (parts[7] << 16) | parts[6]
	      ];
	    };
	  var DNS = {
	  address_map:{
	  id:1,
	  addrs:{
	  },
	  names:{
	  },
	  },
	  lookup_name(name) {
	        // If the name is already a valid ipv4 / ipv6 address, don't generate a fake one.
	        var res = inetPton4(name);
	        if (res !== null) {
	          return name;
	        }
	        res = inetPton6(name);
	        if (res !== null) {
	          return name;
	        }
	  
	        // See if this name is already mapped.
	        var addr;
	  
	        if (DNS.address_map.addrs[name]) {
	          addr = DNS.address_map.addrs[name];
	        } else {
	          var id = DNS.address_map.id++;
	          assert(id < 65535, 'exceeded max address mappings of 65535');
	  
	          addr = '172.29.' + (id & 0xff) + '.' + (id & 0xff00);
	  
	          DNS.address_map.names[addr] = name;
	          DNS.address_map.addrs[name] = addr;
	        }
	  
	        return addr;
	      },
	  lookup_addr(addr) {
	        if (DNS.address_map.names[addr]) {
	          return DNS.address_map.names[addr];
	        }
	  
	        return null;
	      },
	  };
	  /** @param {boolean=} allowNull */
	  var getSocketAddress = (addrp, addrlen, allowNull) => {
	      if (allowNull && addrp === 0) return null;
	      var info = readSockaddr(addrp, addrlen);
	      if (info.errno) throw new FS.ErrnoError(info.errno);
	      info.addr = DNS.lookup_addr(info.addr) || info.addr;
	      return info;
	    };
	  function ___syscall_connect(fd, addr, addrlen, d1, d2, d3) {
	  try {
	  
	      var sock = getSocketFromFD(fd);
	      var info = getSocketAddress(addr, addrlen);
	      sock.sock_ops.connect(sock, info.addr, info.port);
	      return 0;
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return -e.errno;
	  }
	  }

	  function ___syscall_faccessat(dirfd, path, amode, flags) {
	  try {
	  
	      path = SYSCALLS.getStr(path);
	      path = SYSCALLS.calculateAt(dirfd, path);
	      if (amode & ~7) {
	        // need a valid mode
	        return -28;
	      }
	      var lookup = FS.lookupPath(path, { follow: true });
	      var node = lookup.node;
	      if (!node) {
	        return -44;
	      }
	      var perms = '';
	      if (amode & 4) perms += 'r';
	      if (amode & 2) perms += 'w';
	      if (amode & 1) perms += 'x';
	      if (perms /* otherwise, they've just passed F_OK */ && FS.nodePermissions(node, perms)) {
	        return -2;
	      }
	      return 0;
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return -e.errno;
	  }
	  }

	  var ___syscall_fadvise64 = (fd, offset, len, advice) => {
	      return 0; // your advice is important to us (but we can't use it)
	    };

	  function ___syscall_fchmod(fd, mode) {
	  try {
	  
	      FS.fchmod(fd, mode);
	      return 0;
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return -e.errno;
	  }
	  }

	  function ___syscall_fcntl64(fd, cmd, varargs) {
	  SYSCALLS.varargs = varargs;
	  try {
	  
	      var stream = SYSCALLS.getStreamFromFD(fd);
	      switch (cmd) {
	        case 0: {
	          var arg = SYSCALLS.get();
	          if (arg < 0) {
	            return -28;
	          }
	          while (FS.streams[arg]) {
	            arg++;
	          }
	          var newStream;
	          newStream = FS.dupStream(stream, arg);
	          return newStream.fd;
	        }
	        case 1:
	        case 2:
	          return 0;  // FD_CLOEXEC makes no sense for a single process.
	        case 3:
	          return stream.flags;
	        case 4: {
	          var arg = SYSCALLS.get();
	          stream.flags |= arg;
	          return 0;
	        }
	        case 12: {
	          var arg = SYSCALLS.getp();
	          var offset = 0;
	          // We're always unlocked.
	          HEAP16[(((arg)+(offset))>>1)] = 2;
	          return 0;
	        }
	        case 13:
	        case 14:
	          return 0; // Pretend that the locking is successful.
	      }
	      return -28;
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return -e.errno;
	  }
	  }

	  function ___syscall_fstat64(fd, buf) {
	  try {
	  
	      var stream = SYSCALLS.getStreamFromFD(fd);
	      return SYSCALLS.doStat(FS.stat, stream.path, buf);
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return -e.errno;
	  }
	  }

	  function ___syscall_statfs64(path, size, buf) {
	  try {
	  
	      path = SYSCALLS.getStr(path);
	      // NOTE: None of the constants here are true. We're just returning safe and
	      //       sane values.
	      HEAP32[(((buf)+(4))>>2)] = 4096;
	      HEAP32[(((buf)+(40))>>2)] = 4096;
	      HEAP32[(((buf)+(8))>>2)] = 1000000;
	      HEAP32[(((buf)+(12))>>2)] = 500000;
	      HEAP32[(((buf)+(16))>>2)] = 500000;
	      HEAP32[(((buf)+(20))>>2)] = FS.nextInode;
	      HEAP32[(((buf)+(24))>>2)] = 1000000;
	      HEAP32[(((buf)+(28))>>2)] = 42;
	      HEAP32[(((buf)+(44))>>2)] = 2;  // ST_NOSUID
	      HEAP32[(((buf)+(36))>>2)] = 255;
	      return 0;
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return -e.errno;
	  }
	  }
	  
	  function ___syscall_fstatfs64(fd, size, buf) {
	  try {
	  
	      var stream = SYSCALLS.getStreamFromFD(fd);
	      return ___syscall_statfs64(0, size, buf);
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return -e.errno;
	  }
	  }

	  var MAX_INT53 = 9007199254740992;
	  
	  var MIN_INT53 = -9007199254740992;
	  var bigintToI53Checked = (num) => (num < MIN_INT53 || num > MAX_INT53) ? NaN : Number(num);
	  function ___syscall_ftruncate64(fd, length) {
	    length = bigintToI53Checked(length);
	  
	    
	  try {
	  
	      if (isNaN(length)) return 61;
	      FS.ftruncate(fd, length);
	      return 0;
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return -e.errno;
	  }
	  }

	  
	  var stringToUTF8 = (str, outPtr, maxBytesToWrite) => {
	      return stringToUTF8Array(str, HEAPU8, outPtr, maxBytesToWrite);
	    };
	  function ___syscall_getcwd(buf, size) {
	  try {
	  
	      if (size === 0) return -28;
	      var cwd = FS.cwd();
	      var cwdLengthInBytes = lengthBytesUTF8(cwd) + 1;
	      if (size < cwdLengthInBytes) return -68;
	      stringToUTF8(cwd, buf, size);
	      return cwdLengthInBytes;
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return -e.errno;
	  }
	  }

	  
	  function ___syscall_getdents64(fd, dirp, count) {
	  try {
	  
	      var stream = SYSCALLS.getStreamFromFD(fd);
	      stream.getdents ||= FS.readdir(stream.path);
	  
	      var struct_size = 280;
	      var pos = 0;
	      var off = FS.llseek(stream, 0, 1);
	  
	      var idx = Math.floor(off / struct_size);
	  
	      while (idx < stream.getdents.length && pos + struct_size <= count) {
	        var id;
	        var type;
	        var name = stream.getdents[idx];
	        if (name === '.') {
	          id = stream.node.id;
	          type = 4; // DT_DIR
	        }
	        else if (name === '..') {
	          var lookup = FS.lookupPath(stream.path, { parent: true });
	          id = lookup.node.id;
	          type = 4; // DT_DIR
	        }
	        else {
	          var child = FS.lookupNode(stream.node, name);
	          id = child.id;
	          type = FS.isChrdev(child.mode) ? 2 :  // DT_CHR, character device.
	                 FS.isDir(child.mode) ? 4 :     // DT_DIR, directory.
	                 FS.isLink(child.mode) ? 10 :   // DT_LNK, symbolic link.
	                 8;                             // DT_REG, regular file.
	        }
	        HEAP64[((dirp + pos)>>3)] = BigInt(id);
	        HEAP64[(((dirp + pos)+(8))>>3)] = BigInt((idx + 1) * struct_size);
	        HEAP16[(((dirp + pos)+(16))>>1)] = 280;
	        HEAP8[(dirp + pos)+(18)] = type;
	        stringToUTF8(name, dirp + pos + 19, 256);
	        pos += struct_size;
	        idx += 1;
	      }
	      FS.llseek(stream, idx * struct_size, 0);
	      return pos;
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return -e.errno;
	  }
	  }

	  function ___syscall_ioctl(fd, op, varargs) {
	  SYSCALLS.varargs = varargs;
	  try {
	  
	      var stream = SYSCALLS.getStreamFromFD(fd);
	      switch (op) {
	        case 21509: {
	          if (!stream.tty) return -59;
	          return 0;
	        }
	        case 21505: {
	          if (!stream.tty) return -59;
	          if (stream.tty.ops.ioctl_tcgets) {
	            var termios = stream.tty.ops.ioctl_tcgets(stream);
	            var argp = SYSCALLS.getp();
	            HEAP32[((argp)>>2)] = termios.c_iflag || 0;
	            HEAP32[(((argp)+(4))>>2)] = termios.c_oflag || 0;
	            HEAP32[(((argp)+(8))>>2)] = termios.c_cflag || 0;
	            HEAP32[(((argp)+(12))>>2)] = termios.c_lflag || 0;
	            for (var i = 0; i < 32; i++) {
	              HEAP8[(argp + i)+(17)] = termios.c_cc[i] || 0;
	            }
	            return 0;
	          }
	          return 0;
	        }
	        case 21510:
	        case 21511:
	        case 21512: {
	          if (!stream.tty) return -59;
	          return 0; // no-op, not actually adjusting terminal settings
	        }
	        case 21506:
	        case 21507:
	        case 21508: {
	          if (!stream.tty) return -59;
	          if (stream.tty.ops.ioctl_tcsets) {
	            var argp = SYSCALLS.getp();
	            var c_iflag = HEAP32[((argp)>>2)];
	            var c_oflag = HEAP32[(((argp)+(4))>>2)];
	            var c_cflag = HEAP32[(((argp)+(8))>>2)];
	            var c_lflag = HEAP32[(((argp)+(12))>>2)];
	            var c_cc = [];
	            for (var i = 0; i < 32; i++) {
	              c_cc.push(HEAP8[(argp + i)+(17)]);
	            }
	            return stream.tty.ops.ioctl_tcsets(stream.tty, op, { c_iflag, c_oflag, c_cflag, c_lflag, c_cc });
	          }
	          return 0; // no-op, not actually adjusting terminal settings
	        }
	        case 21519: {
	          if (!stream.tty) return -59;
	          var argp = SYSCALLS.getp();
	          HEAP32[((argp)>>2)] = 0;
	          return 0;
	        }
	        case 21520: {
	          if (!stream.tty) return -59;
	          return -28; // not supported
	        }
	        case 21531: {
	          var argp = SYSCALLS.getp();
	          return FS.ioctl(stream, op, argp);
	        }
	        case 21523: {
	          // TODO: in theory we should write to the winsize struct that gets
	          // passed in, but for now musl doesn't read anything on it
	          if (!stream.tty) return -59;
	          if (stream.tty.ops.ioctl_tiocgwinsz) {
	            var winsize = stream.tty.ops.ioctl_tiocgwinsz(stream.tty);
	            var argp = SYSCALLS.getp();
	            HEAP16[((argp)>>1)] = winsize[0];
	            HEAP16[(((argp)+(2))>>1)] = winsize[1];
	          }
	          return 0;
	        }
	        case 21524: {
	          // TODO: technically, this ioctl call should change the window size.
	          // but, since emscripten doesn't have any concept of a terminal window
	          // yet, we'll just silently throw it away as we do TIOCGWINSZ
	          if (!stream.tty) return -59;
	          return 0;
	        }
	        case 21515: {
	          if (!stream.tty) return -59;
	          return 0;
	        }
	        default: return -28; // not supported
	      }
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return -e.errno;
	  }
	  }

	  function ___syscall_lstat64(path, buf) {
	  try {
	  
	      path = SYSCALLS.getStr(path);
	      return SYSCALLS.doStat(FS.lstat, path, buf);
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return -e.errno;
	  }
	  }

	  function ___syscall_mkdirat(dirfd, path, mode) {
	  try {
	  
	      path = SYSCALLS.getStr(path);
	      path = SYSCALLS.calculateAt(dirfd, path);
	      // remove a trailing slash, if one - /a/b/ has basename of '', but
	      // we want to create b in the context of this function
	      path = PATH.normalize(path);
	      if (path[path.length-1] === '/') path = path.substr(0, path.length-1);
	      FS.mkdir(path, mode, 0);
	      return 0;
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return -e.errno;
	  }
	  }

	  function ___syscall_newfstatat(dirfd, path, buf, flags) {
	  try {
	  
	      path = SYSCALLS.getStr(path);
	      var nofollow = flags & 256;
	      var allowEmpty = flags & 4096;
	      flags = flags & (~6400);
	      path = SYSCALLS.calculateAt(dirfd, path, allowEmpty);
	      return SYSCALLS.doStat(nofollow ? FS.lstat : FS.stat, path, buf);
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return -e.errno;
	  }
	  }

	  function ___syscall_openat(dirfd, path, flags, varargs) {
	  SYSCALLS.varargs = varargs;
	  try {
	  
	      path = SYSCALLS.getStr(path);
	      path = SYSCALLS.calculateAt(dirfd, path);
	      var mode = varargs ? SYSCALLS.get() : 0;
	      return FS.open(path, flags, mode).fd;
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return -e.errno;
	  }
	  }

	  
	  
	  function ___syscall_readlinkat(dirfd, path, buf, bufsize) {
	  try {
	  
	      path = SYSCALLS.getStr(path);
	      path = SYSCALLS.calculateAt(dirfd, path);
	      if (bufsize <= 0) return -28;
	      var ret = FS.readlink(path);
	  
	      var len = Math.min(bufsize, lengthBytesUTF8(ret));
	      var endChar = HEAP8[buf+len];
	      stringToUTF8(ret, buf, bufsize+1);
	      // readlink is one of the rare functions that write out a C string, but does never append a null to the output buffer(!)
	      // stringToUTF8() always appends a null byte, so restore the character under the null byte after the write.
	      HEAP8[buf+len] = endChar;
	      return len;
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return -e.errno;
	  }
	  }

	  function ___syscall_renameat(olddirfd, oldpath, newdirfd, newpath) {
	  try {
	  
	      oldpath = SYSCALLS.getStr(oldpath);
	      newpath = SYSCALLS.getStr(newpath);
	      oldpath = SYSCALLS.calculateAt(olddirfd, oldpath);
	      newpath = SYSCALLS.calculateAt(newdirfd, newpath);
	      FS.rename(oldpath, newpath);
	      return 0;
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return -e.errno;
	  }
	  }

	  function ___syscall_rmdir(path) {
	  try {
	  
	      path = SYSCALLS.getStr(path);
	      FS.rmdir(path);
	      return 0;
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return -e.errno;
	  }
	  }

	  
	  function ___syscall_sendto(fd, message, length, flags, addr, addr_len) {
	  try {
	  
	      var sock = getSocketFromFD(fd);
	      var dest = getSocketAddress(addr, addr_len, true);
	      if (!dest) {
	        // send, no address provided
	        return FS.write(sock.stream, HEAP8, message, length);
	      }
	      // sendto an address
	      return sock.sock_ops.sendmsg(sock, HEAP8, message, length, dest.addr, dest.port);
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return -e.errno;
	  }
	  }

	  function ___syscall_socket(domain, type, protocol) {
	  try {
	  
	      var sock = SOCKFS.createSocket(domain, type, protocol);
	      return sock.stream.fd;
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return -e.errno;
	  }
	  }

	  function ___syscall_stat64(path, buf) {
	  try {
	  
	      path = SYSCALLS.getStr(path);
	      return SYSCALLS.doStat(FS.stat, path, buf);
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return -e.errno;
	  }
	  }

	  function ___syscall_symlink(target, linkpath) {
	  try {
	  
	      target = SYSCALLS.getStr(target);
	      linkpath = SYSCALLS.getStr(linkpath);
	      FS.symlink(target, linkpath);
	      return 0;
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return -e.errno;
	  }
	  }

	  function ___syscall_unlinkat(dirfd, path, flags) {
	  try {
	  
	      path = SYSCALLS.getStr(path);
	      path = SYSCALLS.calculateAt(dirfd, path);
	      if (flags === 0) {
	        FS.unlink(path);
	      } else if (flags === 512) {
	        FS.rmdir(path);
	      } else {
	        abort('Invalid flags passed to unlinkat');
	      }
	      return 0;
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return -e.errno;
	  }
	  }

	  var readI53FromI64 = (ptr) => {
	      return HEAPU32[((ptr)>>2)] + HEAP32[(((ptr)+(4))>>2)] * 4294967296;
	    };
	  
	  function ___syscall_utimensat(dirfd, path, times, flags) {
	  try {
	  
	      path = SYSCALLS.getStr(path);
	      path = SYSCALLS.calculateAt(dirfd, path, true);
	      if (!times) {
	        var atime = Date.now();
	        var mtime = atime;
	      } else {
	        var seconds = readI53FromI64(times);
	        var nanoseconds = HEAP32[(((times)+(8))>>2)];
	        atime = (seconds*1000) + (nanoseconds/(1000*1000));
	        times += 16;
	        seconds = readI53FromI64(times);
	        nanoseconds = HEAP32[(((times)+(8))>>2)];
	        mtime = (seconds*1000) + (nanoseconds/(1000*1000));
	      }
	      FS.utime(path, atime, mtime);
	      return 0;
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return -e.errno;
	  }
	  }

	  var nowIsMonotonic = 1;
	  var __emscripten_get_now_is_monotonic = () => nowIsMonotonic;

	  function __gmtime_js(time, tmPtr) {
	    time = bigintToI53Checked(time);
	  
	    
	      var date = new Date(time * 1000);
	      HEAP32[((tmPtr)>>2)] = date.getUTCSeconds();
	      HEAP32[(((tmPtr)+(4))>>2)] = date.getUTCMinutes();
	      HEAP32[(((tmPtr)+(8))>>2)] = date.getUTCHours();
	      HEAP32[(((tmPtr)+(12))>>2)] = date.getUTCDate();
	      HEAP32[(((tmPtr)+(16))>>2)] = date.getUTCMonth();
	      HEAP32[(((tmPtr)+(20))>>2)] = date.getUTCFullYear()-1900;
	      HEAP32[(((tmPtr)+(24))>>2)] = date.getUTCDay();
	      var start = Date.UTC(date.getUTCFullYear(), 0, 1, 0, 0, 0, 0);
	      var yday = ((date.getTime() - start) / (1000 * 60 * 60 * 24))|0;
	      HEAP32[(((tmPtr)+(28))>>2)] = yday;
	  }

	  var isLeapYear = (year) => year%4 === 0 && (year%100 !== 0 || year%400 === 0);
	  
	  var MONTH_DAYS_LEAP_CUMULATIVE = [0,31,60,91,121,152,182,213,244,274,305,335];
	  
	  var MONTH_DAYS_REGULAR_CUMULATIVE = [0,31,59,90,120,151,181,212,243,273,304,334];
	  var ydayFromDate = (date) => {
	      var leap = isLeapYear(date.getFullYear());
	      var monthDaysCumulative = (leap ? MONTH_DAYS_LEAP_CUMULATIVE : MONTH_DAYS_REGULAR_CUMULATIVE);
	      var yday = monthDaysCumulative[date.getMonth()] + date.getDate() - 1; // -1 since it's days since Jan 1
	  
	      return yday;
	    };
	  
	  function __localtime_js(time, tmPtr) {
	    time = bigintToI53Checked(time);
	  
	    
	      var date = new Date(time*1000);
	      HEAP32[((tmPtr)>>2)] = date.getSeconds();
	      HEAP32[(((tmPtr)+(4))>>2)] = date.getMinutes();
	      HEAP32[(((tmPtr)+(8))>>2)] = date.getHours();
	      HEAP32[(((tmPtr)+(12))>>2)] = date.getDate();
	      HEAP32[(((tmPtr)+(16))>>2)] = date.getMonth();
	      HEAP32[(((tmPtr)+(20))>>2)] = date.getFullYear()-1900;
	      HEAP32[(((tmPtr)+(24))>>2)] = date.getDay();
	  
	      var yday = ydayFromDate(date)|0;
	      HEAP32[(((tmPtr)+(28))>>2)] = yday;
	      HEAP32[(((tmPtr)+(36))>>2)] = -(date.getTimezoneOffset() * 60);
	  
	      // Attention: DST is in December in South, and some regions don't have DST at all.
	      var start = new Date(date.getFullYear(), 0, 1);
	      var summerOffset = new Date(date.getFullYear(), 6, 1).getTimezoneOffset();
	      var winterOffset = start.getTimezoneOffset();
	      var dst = (summerOffset != winterOffset && date.getTimezoneOffset() == Math.min(winterOffset, summerOffset))|0;
	      HEAP32[(((tmPtr)+(32))>>2)] = dst;
	  }

	  
	  
	  
	  
	  
	  function __mmap_js(len, prot, flags, fd, offset, allocated, addr) {
	    offset = bigintToI53Checked(offset);
	  
	    
	  try {
	  
	      if (isNaN(offset)) return 61;
	      var stream = SYSCALLS.getStreamFromFD(fd);
	      var res = FS.mmap(stream, len, offset, prot, flags);
	      var ptr = res.ptr;
	      HEAP32[((allocated)>>2)] = res.allocated;
	      HEAPU32[((addr)>>2)] = ptr;
	      return 0;
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return -e.errno;
	  }
	  }

	  
	  function __msync_js(addr, len, prot, flags, fd, offset) {
	    offset = bigintToI53Checked(offset);
	  
	    
	  try {
	  
	      if (isNaN(offset)) return 61;
	      SYSCALLS.doMsync(addr, SYSCALLS.getStreamFromFD(fd), len, flags, offset);
	      return 0;
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return -e.errno;
	  }
	  }

	  
	  function __munmap_js(addr, len, prot, flags, fd, offset) {
	    offset = bigintToI53Checked(offset);
	  
	    
	  try {
	  
	      var stream = SYSCALLS.getStreamFromFD(fd);
	      if (prot & 2) {
	        SYSCALLS.doMsync(addr, stream, len, flags, offset);
	      }
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return -e.errno;
	  }
	  }

	  var __tzset_js = (timezone, daylight, std_name, dst_name) => {
	      // TODO: Use (malleable) environment variables instead of system settings.
	      var currentYear = new Date().getFullYear();
	      var winter = new Date(currentYear, 0, 1);
	      var summer = new Date(currentYear, 6, 1);
	      var winterOffset = winter.getTimezoneOffset();
	      var summerOffset = summer.getTimezoneOffset();
	  
	      // Local standard timezone offset. Local standard time is not adjusted for
	      // daylight savings.  This code uses the fact that getTimezoneOffset returns
	      // a greater value during Standard Time versus Daylight Saving Time (DST).
	      // Thus it determines the expected output during Standard Time, and it
	      // compares whether the output of the given date the same (Standard) or less
	      // (DST).
	      var stdTimezoneOffset = Math.max(winterOffset, summerOffset);
	  
	      // timezone is specified as seconds west of UTC ("The external variable
	      // `timezone` shall be set to the difference, in seconds, between
	      // Coordinated Universal Time (UTC) and local standard time."), the same
	      // as returned by stdTimezoneOffset.
	      // See http://pubs.opengroup.org/onlinepubs/009695399/functions/tzset.html
	      HEAPU32[((timezone)>>2)] = stdTimezoneOffset * 60;
	  
	      HEAP32[((daylight)>>2)] = Number(winterOffset != summerOffset);
	  
	      function extractZone(date) {
	        var match = date.toTimeString().match(/\(([A-Za-z ]+)\)$/);
	        return match ? match[1] : "GMT";
	      }      var winterName = extractZone(winter);
	      var summerName = extractZone(summer);
	      if (summerOffset < winterOffset) {
	        // Northern hemisphere
	        stringToUTF8(winterName, std_name, 7);
	        stringToUTF8(summerName, dst_name, 7);
	      } else {
	        stringToUTF8(winterName, dst_name, 7);
	        stringToUTF8(summerName, std_name, 7);
	      }
	    };

	  var _abort = () => {
	      abort('');
	    };

	  var _emscripten_date_now = () => Date.now();

	  
	  var runtimeKeepaliveCounter = 0;
	  var keepRuntimeAlive = () => noExitRuntime || runtimeKeepaliveCounter > 0;
	  var _proc_exit = (code) => {
	      EXITSTATUS = code;
	      if (!keepRuntimeAlive()) {
	        Module['onExit']?.(code);
	        ABORT = true;
	      }
	      quit_(code, new ExitStatus(code));
	    };
	  
	  /** @suppress {duplicate } */
	  /** @param {boolean|number=} implicit */
	  var exitJS = (status, implicit) => {
	      EXITSTATUS = status;
	  
	      if (!keepRuntimeAlive()) {
	        exitRuntime();
	      }
	  
	      _proc_exit(status);
	    };
	  var _exit = exitJS;
	  
	  var __emscripten_runtime_keepalive_clear = () => {
	      noExitRuntime = false;
	      runtimeKeepaliveCounter = 0;
	    };
	  
	  var _emscripten_force_exit = (status) => {
	      __emscripten_runtime_keepalive_clear();
	      _exit(status);
	    };
	  Module['_emscripten_force_exit'] = _emscripten_force_exit;

	  var getHeapMax = () =>
	      // Stay one Wasm page short of 4GB: while e.g. Chrome is able to allocate
	      // full 4GB Wasm memories, the size will wrap back to 0 bytes in Wasm side
	      // for any code that deals with heap sizes, which would require special
	      // casing all heap size related code to treat 0 specially.
	      2147483648;
	  var _emscripten_get_heap_max = () => getHeapMax();

	  var _emscripten_get_now;
	      // Modern environment where performance.now() is supported:
	      // N.B. a shorter form "_emscripten_get_now = performance.now;" is
	      // unfortunately not allowed even in current browsers (e.g. FF Nightly 75).
	      _emscripten_get_now = () => performance.now();

	  var _emscripten_get_now_res = () => { // return resolution of get_now, in nanoseconds
	      if (ENVIRONMENT_IS_NODE) {
	        return 1; // nanoseconds
	      }
	      // Modern environment where performance.now() is supported:
	      return 1000; // microseconds (1/1000 of a millisecond)
	    };

	  
	  var growMemory = (size) => {
	      var b = wasmMemory.buffer;
	      var pages = (size - b.byteLength + 65535) / 65536;
	      try {
	        // round size grow request up to wasm page size (fixed 64KB per spec)
	        wasmMemory.grow(pages); // .grow() takes a delta compared to the previous size
	        updateMemoryViews();
	        return 1 /*success*/;
	      } catch(e) {
	      }
	      // implicit 0 return to save code size (caller will cast "undefined" into 0
	      // anyhow)
	    };
	  var _emscripten_resize_heap = (requestedSize) => {
	      var oldSize = HEAPU8.length;
	      // With CAN_ADDRESS_2GB or MEMORY64, pointers are already unsigned.
	      requestedSize >>>= 0;
	      // With multithreaded builds, races can happen (another thread might increase the size
	      // in between), so return a failure, and let the caller retry.
	  
	      // Memory resize rules:
	      // 1.  Always increase heap size to at least the requested size, rounded up
	      //     to next page multiple.
	      // 2a. If MEMORY_GROWTH_LINEAR_STEP == -1, excessively resize the heap
	      //     geometrically: increase the heap size according to
	      //     MEMORY_GROWTH_GEOMETRIC_STEP factor (default +20%), At most
	      //     overreserve by MEMORY_GROWTH_GEOMETRIC_CAP bytes (default 96MB).
	      // 2b. If MEMORY_GROWTH_LINEAR_STEP != -1, excessively resize the heap
	      //     linearly: increase the heap size by at least
	      //     MEMORY_GROWTH_LINEAR_STEP bytes.
	      // 3.  Max size for the heap is capped at 2048MB-WASM_PAGE_SIZE, or by
	      //     MAXIMUM_MEMORY, or by ASAN limit, depending on which is smallest
	      // 4.  If we were unable to allocate as much memory, it may be due to
	      //     over-eager decision to excessively reserve due to (3) above.
	      //     Hence if an allocation fails, cut down on the amount of excess
	      //     growth, in an attempt to succeed to perform a smaller allocation.
	  
	      // A limit is set for how much we can grow. We should not exceed that
	      // (the wasm binary specifies it, so if we tried, we'd fail anyhow).
	      var maxHeapSize = getHeapMax();
	      if (requestedSize > maxHeapSize) {
	        return false;
	      }
	  
	      var alignUp = (x, multiple) => x + (multiple - x % multiple) % multiple;
	  
	      // Loop through potential heap size increases. If we attempt a too eager
	      // reservation that fails, cut down on the attempted size and reserve a
	      // smaller bump instead. (max 3 times, chosen somewhat arbitrarily)
	      for (var cutDown = 1; cutDown <= 4; cutDown *= 2) {
	        var overGrownHeapSize = oldSize * (1 + 0.2 / cutDown); // ensure geometric growth
	        // but limit overreserving (default to capping at +96MB overgrowth at most)
	        overGrownHeapSize = Math.min(overGrownHeapSize, requestedSize + 100663296 );
	  
	        var newSize = Math.min(maxHeapSize, alignUp(Math.max(requestedSize, overGrownHeapSize), 65536));
	  
	        var replacement = growMemory(newSize);
	        if (replacement) {
	  
	          return true;
	        }
	      }
	      return false;
	    };

	  var ENV = {
	  };
	  
	  var getExecutableName = () => {
	      return thisProgram || './this.program';
	    };
	  var getEnvStrings = () => {
	      if (!getEnvStrings.strings) {
	        // Default values.
	        // Browser language detection #8751
	        var lang = ((typeof navigator == 'object' && navigator.languages && navigator.languages[0]) || 'C').replace('-', '_') + '.UTF-8';
	        var env = {
	          'USER': 'web_user',
	          'LOGNAME': 'web_user',
	          'PATH': '/',
	          'PWD': '/',
	          'HOME': '/home/web_user',
	          'LANG': lang,
	          '_': getExecutableName()
	        };
	        // Apply the user-provided values, if any.
	        for (var x in ENV) {
	          // x is a key in ENV; if ENV[x] is undefined, that means it was
	          // explicitly set to be so. We allow user code to do that to
	          // force variables with default values to remain unset.
	          if (ENV[x] === undefined) delete env[x];
	          else env[x] = ENV[x];
	        }
	        var strings = [];
	        for (var x in env) {
	          strings.push(`${x}=${env[x]}`);
	        }
	        getEnvStrings.strings = strings;
	      }
	      return getEnvStrings.strings;
	    };
	  
	  var stringToAscii = (str, buffer) => {
	      for (var i = 0; i < str.length; ++i) {
	        HEAP8[buffer++] = str.charCodeAt(i);
	      }
	      // Null-terminate the string
	      HEAP8[buffer] = 0;
	    };
	  var _environ_get = (__environ, environ_buf) => {
	      var bufSize = 0;
	      getEnvStrings().forEach((string, i) => {
	        var ptr = environ_buf + bufSize;
	        HEAPU32[(((__environ)+(i*4))>>2)] = ptr;
	        stringToAscii(string, ptr);
	        bufSize += string.length + 1;
	      });
	      return 0;
	    };

	  var _environ_sizes_get = (penviron_count, penviron_buf_size) => {
	      var strings = getEnvStrings();
	      HEAPU32[((penviron_count)>>2)] = strings.length;
	      var bufSize = 0;
	      strings.forEach((string) => bufSize += string.length + 1);
	      HEAPU32[((penviron_buf_size)>>2)] = bufSize;
	      return 0;
	    };


	  function _fd_close(fd) {
	  try {
	  
	      var stream = SYSCALLS.getStreamFromFD(fd);
	      FS.close(stream);
	      return 0;
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return e.errno;
	  }
	  }

	  function _fd_fdstat_get(fd, pbuf) {
	  try {
	  
	      var rightsBase = 0;
	      var rightsInheriting = 0;
	      var flags = 0;
	      {
	        var stream = SYSCALLS.getStreamFromFD(fd);
	        // All character devices are terminals (other things a Linux system would
	        // assume is a character device, like the mouse, we have special APIs for).
	        var type = stream.tty ? 2 :
	                   FS.isDir(stream.mode) ? 3 :
	                   FS.isLink(stream.mode) ? 7 :
	                   4;
	      }
	      HEAP8[pbuf] = type;
	      HEAP16[(((pbuf)+(2))>>1)] = flags;
	      HEAP64[(((pbuf)+(8))>>3)] = BigInt(rightsBase);
	      HEAP64[(((pbuf)+(16))>>3)] = BigInt(rightsInheriting);
	      return 0;
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return e.errno;
	  }
	  }

	  /** @param {number=} offset */
	  var doReadv = (stream, iov, iovcnt, offset) => {
	      var ret = 0;
	      for (var i = 0; i < iovcnt; i++) {
	        var ptr = HEAPU32[((iov)>>2)];
	        var len = HEAPU32[(((iov)+(4))>>2)];
	        iov += 8;
	        var curr = FS.read(stream, HEAP8, ptr, len, offset);
	        if (curr < 0) return -1;
	        ret += curr;
	        if (curr < len) break; // nothing more to read
	        if (typeof offset !== 'undefined') {
	          offset += curr;
	        }
	      }
	      return ret;
	    };
	  
	  
	  function _fd_pread(fd, iov, iovcnt, offset, pnum) {
	    offset = bigintToI53Checked(offset);
	  
	    
	  try {
	  
	      if (isNaN(offset)) return 61;
	      var stream = SYSCALLS.getStreamFromFD(fd);
	      var num = doReadv(stream, iov, iovcnt, offset);
	      HEAPU32[((pnum)>>2)] = num;
	      return 0;
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return e.errno;
	  }
	  }

	  /** @param {number=} offset */
	  var doWritev = (stream, iov, iovcnt, offset) => {
	      var ret = 0;
	      for (var i = 0; i < iovcnt; i++) {
	        var ptr = HEAPU32[((iov)>>2)];
	        var len = HEAPU32[(((iov)+(4))>>2)];
	        iov += 8;
	        var curr = FS.write(stream, HEAP8, ptr, len, offset);
	        if (curr < 0) return -1;
	        ret += curr;
	        if (typeof offset !== 'undefined') {
	          offset += curr;
	        }
	      }
	      return ret;
	    };
	  
	  
	  function _fd_pwrite(fd, iov, iovcnt, offset, pnum) {
	    offset = bigintToI53Checked(offset);
	  
	    
	  try {
	  
	      if (isNaN(offset)) return 61;
	      var stream = SYSCALLS.getStreamFromFD(fd);
	      var num = doWritev(stream, iov, iovcnt, offset);
	      HEAPU32[((pnum)>>2)] = num;
	      return 0;
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return e.errno;
	  }
	  }

	  
	  function _fd_read(fd, iov, iovcnt, pnum) {
	  try {
	  
	      var stream = SYSCALLS.getStreamFromFD(fd);
	      var num = doReadv(stream, iov, iovcnt);
	      HEAPU32[((pnum)>>2)] = num;
	      return 0;
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return e.errno;
	  }
	  }

	  
	  function _fd_seek(fd, offset, whence, newOffset) {
	    offset = bigintToI53Checked(offset);
	  
	    
	  try {
	  
	      if (isNaN(offset)) return 61;
	      var stream = SYSCALLS.getStreamFromFD(fd);
	      FS.llseek(stream, offset, whence);
	      HEAP64[((newOffset)>>3)] = BigInt(stream.position);
	      if (stream.getdents && offset === 0 && whence === 0) stream.getdents = null; // reset readdir state
	      return 0;
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return e.errno;
	  }
	  }

	  function _fd_sync(fd) {
	  try {
	  
	      var stream = SYSCALLS.getStreamFromFD(fd);
	      if (stream.stream_ops?.fsync) {
	        return stream.stream_ops.fsync(stream);
	      }
	      return 0; // we can't do anything synchronously; the in-memory FS is already synced to
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return e.errno;
	  }
	  }

	  
	  function _fd_write(fd, iov, iovcnt, pnum) {
	  try {
	  
	      var stream = SYSCALLS.getStreamFromFD(fd);
	      var num = doWritev(stream, iov, iovcnt);
	      HEAPU32[((pnum)>>2)] = num;
	      return 0;
	    } catch (e) {
	    if (typeof FS == 'undefined' || !(e.name === 'ErrnoError')) throw e;
	    return e.errno;
	  }
	  }

	  var DOTNET = {
	  setup:function setup(emscriptenBuildOptions) {
	      // USE_PTHREADS is emscripten's define symbol, which is passed to acorn optimizer, so we could use it here
	      const modulePThread = {};
	      const ENVIRONMENT_IS_PTHREAD = false;
	      const dotnet_replacements = {
	          fetch: globalThis.fetch,
	          ENVIRONMENT_IS_WORKER,
	          require,
	          modulePThread,
	          scriptDirectory,
	      };
	  
	      ENVIRONMENT_IS_WORKER = dotnet_replacements.ENVIRONMENT_IS_WORKER;
	      Module.__dotnet_runtime.initializeReplacements(dotnet_replacements);
	      noExitRuntime = dotnet_replacements.noExitRuntime;
	      fetch$1 = dotnet_replacements.fetch;
	      require = dotnet_replacements.require;
	      _scriptDir = scriptDirectory = dotnet_replacements.scriptDirectory;
	      Module.__dotnet_runtime.passEmscriptenInternals({
	          isPThread: ENVIRONMENT_IS_PTHREAD,
	          quit_, ExitStatus,
	          updateMemoryViews,
	          getMemory: () => { return wasmMemory; },
	          getWasmIndirectFunctionTable: () => { return wasmTable; },
	      }, emscriptenBuildOptions);
	  
	          Module.__dotnet_runtime.configureEmscriptenStartup(Module);
	  },
	  };
	  function _mono_interp_flush_jitcall_queue(
	  ) {
	  return {runtime_idx:12};//mono_interp_flush_jitcall_queue
	  }

	  function _mono_interp_invoke_wasm_jit_call_trampoline(
	  ) {
	  return {runtime_idx:11};//mono_interp_invoke_wasm_jit_call_trampoline
	  }

	  function _mono_interp_jit_wasm_entry_trampoline(
	  ) {
	  return {runtime_idx:9};//mono_interp_jit_wasm_entry_trampoline
	  }

	  function _mono_interp_jit_wasm_jit_call_trampoline(
	  ) {
	  return {runtime_idx:10};//mono_interp_jit_wasm_jit_call_trampoline
	  }

	  function _mono_interp_record_interp_entry(
	  ) {
	  return {runtime_idx:8};//mono_interp_record_interp_entry
	  }

	  function _mono_interp_tier_prepare_jiterpreter(
	  ) {
	  return {runtime_idx:7};//mono_interp_tier_prepare_jiterpreter
	  }

	  function _mono_wasm_bind_js_import_ST(
	  ) {
	  return {runtime_idx:22};//mono_wasm_bind_js_import_ST
	  }

	  function _mono_wasm_browser_entropy(
	  ) {
	  return {runtime_idx:18};//mono_wasm_browser_entropy
	  }

	  function _mono_wasm_cancel_promise(
	  ) {
	  return {runtime_idx:26};//mono_wasm_cancel_promise
	  }

	  function _mono_wasm_console_clear(
	  ) {
	  return {runtime_idx:20};//mono_wasm_console_clear
	  }

	  function _mono_wasm_free_method_data(
	  ) {
	  return {runtime_idx:13};//mono_wasm_free_method_data
	  }

	  function _mono_wasm_get_locale_info(
	  ) {
	  return {runtime_idx:27};//mono_wasm_get_locale_info
	  }

	  function _mono_wasm_invoke_js_function(
	  ) {
	  return {runtime_idx:23};//mono_wasm_invoke_js_function
	  }

	  function _mono_wasm_invoke_jsimport_ST(
	  ) {
	  return {runtime_idx:24};//mono_wasm_invoke_jsimport_ST
	  }

	  function _mono_wasm_process_current_pid(
	  ) {
	  return {runtime_idx:19};//mono_wasm_process_current_pid
	  }

	  function _mono_wasm_release_cs_owned_object(
	  ) {
	  return {runtime_idx:21};//mono_wasm_release_cs_owned_object
	  }

	  function _mono_wasm_resolve_or_reject_promise(
	  ) {
	  return {runtime_idx:25};//mono_wasm_resolve_or_reject_promise
	  }

	  function _mono_wasm_schedule_timer(
	  ) {
	  return {runtime_idx:0};//mono_wasm_schedule_timer
	  }

	  function _mono_wasm_set_entrypoint_breakpoint(
	  ) {
	  return {runtime_idx:17};//mono_wasm_set_entrypoint_breakpoint
	  }

	  function _mono_wasm_trace_logger(
	  ) {
	  return {runtime_idx:16};//mono_wasm_trace_logger
	  }

	  function _schedule_background_exec(
	  ) {
	  return {runtime_idx:6};//schedule_background_exec
	  }

	  
	  var arraySum = (array, index) => {
	      var sum = 0;
	      for (var i = 0; i <= index; sum += array[i++]) {
	        // no-op
	      }
	      return sum;
	    };
	  
	  
	  var MONTH_DAYS_LEAP = [31,29,31,30,31,30,31,31,30,31,30,31];
	  
	  var MONTH_DAYS_REGULAR = [31,28,31,30,31,30,31,31,30,31,30,31];
	  var addDays = (date, days) => {
	      var newDate = new Date(date.getTime());
	      while (days > 0) {
	        var leap = isLeapYear(newDate.getFullYear());
	        var currentMonth = newDate.getMonth();
	        var daysInCurrentMonth = (leap ? MONTH_DAYS_LEAP : MONTH_DAYS_REGULAR)[currentMonth];
	  
	        if (days > daysInCurrentMonth-newDate.getDate()) {
	          // we spill over to next month
	          days -= (daysInCurrentMonth-newDate.getDate()+1);
	          newDate.setDate(1);
	          if (currentMonth < 11) {
	            newDate.setMonth(currentMonth+1);
	          } else {
	            newDate.setMonth(0);
	            newDate.setFullYear(newDate.getFullYear()+1);
	          }
	        } else {
	          // we stay in current month
	          newDate.setDate(newDate.getDate()+days);
	          return newDate;
	        }
	      }
	  
	      return newDate;
	    };
	  
	  
	  
	  
	  var writeArrayToMemory = (array, buffer) => {
	      HEAP8.set(array, buffer);
	    };
	  
	  var _strftime = (s, maxsize, format, tm) => {
	      // size_t strftime(char *restrict s, size_t maxsize, const char *restrict format, const struct tm *restrict timeptr);
	      // http://pubs.opengroup.org/onlinepubs/009695399/functions/strftime.html
	  
	      var tm_zone = HEAPU32[(((tm)+(40))>>2)];
	  
	      var date = {
	        tm_sec: HEAP32[((tm)>>2)],
	        tm_min: HEAP32[(((tm)+(4))>>2)],
	        tm_hour: HEAP32[(((tm)+(8))>>2)],
	        tm_mday: HEAP32[(((tm)+(12))>>2)],
	        tm_mon: HEAP32[(((tm)+(16))>>2)],
	        tm_year: HEAP32[(((tm)+(20))>>2)],
	        tm_wday: HEAP32[(((tm)+(24))>>2)],
	        tm_yday: HEAP32[(((tm)+(28))>>2)],
	        tm_isdst: HEAP32[(((tm)+(32))>>2)],
	        tm_gmtoff: HEAP32[(((tm)+(36))>>2)],
	        tm_zone: tm_zone ? UTF8ToString(tm_zone) : ''
	      };
	      
	  
	      var pattern = UTF8ToString(format);
	  
	      // expand format
	      var EXPANSION_RULES_1 = {
	        '%c': '%a %b %d %H:%M:%S %Y',     // Replaced by the locale's appropriate date and time representation - e.g., Mon Aug  3 14:02:01 2013
	        '%D': '%m/%d/%y',                 // Equivalent to %m / %d / %y
	        '%F': '%Y-%m-%d',                 // Equivalent to %Y - %m - %d
	        '%h': '%b',                       // Equivalent to %b
	        '%r': '%I:%M:%S %p',              // Replaced by the time in a.m. and p.m. notation
	        '%R': '%H:%M',                    // Replaced by the time in 24-hour notation
	        '%T': '%H:%M:%S',                 // Replaced by the time
	        '%x': '%m/%d/%y',                 // Replaced by the locale's appropriate date representation
	        '%X': '%H:%M:%S',                 // Replaced by the locale's appropriate time representation
	        // Modified Conversion Specifiers
	        '%Ec': '%c',                      // Replaced by the locale's alternative appropriate date and time representation.
	        '%EC': '%C',                      // Replaced by the name of the base year (period) in the locale's alternative representation.
	        '%Ex': '%m/%d/%y',                // Replaced by the locale's alternative date representation.
	        '%EX': '%H:%M:%S',                // Replaced by the locale's alternative time representation.
	        '%Ey': '%y',                      // Replaced by the offset from %EC (year only) in the locale's alternative representation.
	        '%EY': '%Y',                      // Replaced by the full alternative year representation.
	        '%Od': '%d',                      // Replaced by the day of the month, using the locale's alternative numeric symbols, filled as needed with leading zeros if there is any alternative symbol for zero; otherwise, with leading <space> characters.
	        '%Oe': '%e',                      // Replaced by the day of the month, using the locale's alternative numeric symbols, filled as needed with leading <space> characters.
	        '%OH': '%H',                      // Replaced by the hour (24-hour clock) using the locale's alternative numeric symbols.
	        '%OI': '%I',                      // Replaced by the hour (12-hour clock) using the locale's alternative numeric symbols.
	        '%Om': '%m',                      // Replaced by the month using the locale's alternative numeric symbols.
	        '%OM': '%M',                      // Replaced by the minutes using the locale's alternative numeric symbols.
	        '%OS': '%S',                      // Replaced by the seconds using the locale's alternative numeric symbols.
	        '%Ou': '%u',                      // Replaced by the weekday as a number in the locale's alternative representation (Monday=1).
	        '%OU': '%U',                      // Replaced by the week number of the year (Sunday as the first day of the week, rules corresponding to %U ) using the locale's alternative numeric symbols.
	        '%OV': '%V',                      // Replaced by the week number of the year (Monday as the first day of the week, rules corresponding to %V ) using the locale's alternative numeric symbols.
	        '%Ow': '%w',                      // Replaced by the number of the weekday (Sunday=0) using the locale's alternative numeric symbols.
	        '%OW': '%W',                      // Replaced by the week number of the year (Monday as the first day of the week) using the locale's alternative numeric symbols.
	        '%Oy': '%y',                      // Replaced by the year (offset from %C ) using the locale's alternative numeric symbols.
	      };
	      for (var rule in EXPANSION_RULES_1) {
	        pattern = pattern.replace(new RegExp(rule, 'g'), EXPANSION_RULES_1[rule]);
	      }
	  
	      var WEEKDAYS = ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday'];
	      var MONTHS = ['January', 'February', 'March', 'April', 'May', 'June', 'July', 'August', 'September', 'October', 'November', 'December'];
	  
	      function leadingSomething(value, digits, character) {
	        var str = typeof value == 'number' ? value.toString() : (value || '');
	        while (str.length < digits) {
	          str = character[0]+str;
	        }
	        return str;
	      }
	  
	      function leadingNulls(value, digits) {
	        return leadingSomething(value, digits, '0');
	      }
	  
	      function compareByDay(date1, date2) {
	        function sgn(value) {
	          return value < 0 ? -1 : (value > 0 ? 1 : 0);
	        }
	  
	        var compare;
	        if ((compare = sgn(date1.getFullYear()-date2.getFullYear())) === 0) {
	          if ((compare = sgn(date1.getMonth()-date2.getMonth())) === 0) {
	            compare = sgn(date1.getDate()-date2.getDate());
	          }
	        }
	        return compare;
	      }
	  
	      function getFirstWeekStartDate(janFourth) {
	          switch (janFourth.getDay()) {
	            case 0: // Sunday
	              return new Date(janFourth.getFullYear()-1, 11, 29);
	            case 1: // Monday
	              return janFourth;
	            case 2: // Tuesday
	              return new Date(janFourth.getFullYear(), 0, 3);
	            case 3: // Wednesday
	              return new Date(janFourth.getFullYear(), 0, 2);
	            case 4: // Thursday
	              return new Date(janFourth.getFullYear(), 0, 1);
	            case 5: // Friday
	              return new Date(janFourth.getFullYear()-1, 11, 31);
	            case 6: // Saturday
	              return new Date(janFourth.getFullYear()-1, 11, 30);
	          }
	      }
	  
	      function getWeekBasedYear(date) {
	          var thisDate = addDays(new Date(date.tm_year+1900, 0, 1), date.tm_yday);
	  
	          var janFourthThisYear = new Date(thisDate.getFullYear(), 0, 4);
	          var janFourthNextYear = new Date(thisDate.getFullYear()+1, 0, 4);
	  
	          var firstWeekStartThisYear = getFirstWeekStartDate(janFourthThisYear);
	          var firstWeekStartNextYear = getFirstWeekStartDate(janFourthNextYear);
	  
	          if (compareByDay(firstWeekStartThisYear, thisDate) <= 0) {
	            // this date is after the start of the first week of this year
	            if (compareByDay(firstWeekStartNextYear, thisDate) <= 0) {
	              return thisDate.getFullYear()+1;
	            }
	            return thisDate.getFullYear();
	          }
	          return thisDate.getFullYear()-1;
	      }
	  
	      var EXPANSION_RULES_2 = {
	        '%a': (date) => WEEKDAYS[date.tm_wday].substring(0,3) ,
	        '%A': (date) => WEEKDAYS[date.tm_wday],
	        '%b': (date) => MONTHS[date.tm_mon].substring(0,3),
	        '%B': (date) => MONTHS[date.tm_mon],
	        '%C': (date) => {
	          var year = date.tm_year+1900;
	          return leadingNulls((year/100)|0,2);
	        },
	        '%d': (date) => leadingNulls(date.tm_mday, 2),
	        '%e': (date) => leadingSomething(date.tm_mday, 2, ' '),
	        '%g': (date) => {
	          // %g, %G, and %V give values according to the ISO 8601:2000 standard week-based year.
	          // In this system, weeks begin on a Monday and week 1 of the year is the week that includes
	          // January 4th, which is also the week that includes the first Thursday of the year, and
	          // is also the first week that contains at least four days in the year.
	          // If the first Monday of January is the 2nd, 3rd, or 4th, the preceding days are part of
	          // the last week of the preceding year; thus, for Saturday 2nd January 1999,
	          // %G is replaced by 1998 and %V is replaced by 53. If December 29th, 30th,
	          // or 31st is a Monday, it and any following days are part of week 1 of the following year.
	          // Thus, for Tuesday 30th December 1997, %G is replaced by 1998 and %V is replaced by 01.
	  
	          return getWeekBasedYear(date).toString().substring(2);
	        },
	        '%G': getWeekBasedYear,
	        '%H': (date) => leadingNulls(date.tm_hour, 2),
	        '%I': (date) => {
	          var twelveHour = date.tm_hour;
	          if (twelveHour == 0) twelveHour = 12;
	          else if (twelveHour > 12) twelveHour -= 12;
	          return leadingNulls(twelveHour, 2);
	        },
	        '%j': (date) => {
	          // Day of the year (001-366)
	          return leadingNulls(date.tm_mday + arraySum(isLeapYear(date.tm_year+1900) ? MONTH_DAYS_LEAP : MONTH_DAYS_REGULAR, date.tm_mon-1), 3);
	        },
	        '%m': (date) => leadingNulls(date.tm_mon+1, 2),
	        '%M': (date) => leadingNulls(date.tm_min, 2),
	        '%n': () => '\n',
	        '%p': (date) => {
	          if (date.tm_hour >= 0 && date.tm_hour < 12) {
	            return 'AM';
	          }
	          return 'PM';
	        },
	        '%S': (date) => leadingNulls(date.tm_sec, 2),
	        '%t': () => '\t',
	        '%u': (date) => date.tm_wday || 7,
	        '%U': (date) => {
	          var days = date.tm_yday + 7 - date.tm_wday;
	          return leadingNulls(Math.floor(days / 7), 2);
	        },
	        '%V': (date) => {
	          // Replaced by the week number of the year (Monday as the first day of the week)
	          // as a decimal number [01,53]. If the week containing 1 January has four
	          // or more days in the new year, then it is considered week 1.
	          // Otherwise, it is the last week of the previous year, and the next week is week 1.
	          // Both January 4th and the first Thursday of January are always in week 1. [ tm_year, tm_wday, tm_yday]
	          var val = Math.floor((date.tm_yday + 7 - (date.tm_wday + 6) % 7 ) / 7);
	          // If 1 Jan is just 1-3 days past Monday, the previous week
	          // is also in this year.
	          if ((date.tm_wday + 371 - date.tm_yday - 2) % 7 <= 2) {
	            val++;
	          }
	          if (!val) {
	            val = 52;
	            // If 31 December of prev year a Thursday, or Friday of a
	            // leap year, then the prev year has 53 weeks.
	            var dec31 = (date.tm_wday + 7 - date.tm_yday - 1) % 7;
	            if (dec31 == 4 || (dec31 == 5 && isLeapYear(date.tm_year%400-1))) {
	              val++;
	            }
	          } else if (val == 53) {
	            // If 1 January is not a Thursday, and not a Wednesday of a
	            // leap year, then this year has only 52 weeks.
	            var jan1 = (date.tm_wday + 371 - date.tm_yday) % 7;
	            if (jan1 != 4 && (jan1 != 3 || !isLeapYear(date.tm_year)))
	              val = 1;
	          }
	          return leadingNulls(val, 2);
	        },
	        '%w': (date) => date.tm_wday,
	        '%W': (date) => {
	          var days = date.tm_yday + 7 - ((date.tm_wday + 6) % 7);
	          return leadingNulls(Math.floor(days / 7), 2);
	        },
	        '%y': (date) => {
	          // Replaced by the last two digits of the year as a decimal number [00,99]. [ tm_year]
	          return (date.tm_year+1900).toString().substring(2);
	        },
	        // Replaced by the year as a decimal number (for example, 1997). [ tm_year]
	        '%Y': (date) => date.tm_year+1900,
	        '%z': (date) => {
	          // Replaced by the offset from UTC in the ISO 8601:2000 standard format ( +hhmm or -hhmm ).
	          // For example, "-0430" means 4 hours 30 minutes behind UTC (west of Greenwich).
	          var off = date.tm_gmtoff;
	          var ahead = off >= 0;
	          off = Math.abs(off) / 60;
	          // convert from minutes into hhmm format (which means 60 minutes = 100 units)
	          off = (off / 60)*100 + (off % 60);
	          return (ahead ? '+' : '-') + String("0000" + off).slice(-4);
	        },
	        '%Z': (date) => date.tm_zone,
	        '%%': () => '%'
	      };
	  
	      // Replace %% with a pair of NULLs (which cannot occur in a C string), then
	      // re-inject them after processing.
	      pattern = pattern.replace(/%%/g, '\0\0');
	      for (var rule in EXPANSION_RULES_2) {
	        if (pattern.includes(rule)) {
	          pattern = pattern.replace(new RegExp(rule, 'g'), EXPANSION_RULES_2[rule](date));
	        }
	      }
	      pattern = pattern.replace(/\0\0/g, '%');
	  
	      var bytes = intArrayFromString(pattern, false);
	      if (bytes.length > maxsize) {
	        return 0;
	      }
	  
	      writeArrayToMemory(bytes, s);
	      return bytes.length-1;
	    };



	  var getCFunc = (ident) => {
	      var func = Module['_' + ident]; // closure exported function
	      return func;
	    };
	  
	  
	  
	  var stringToUTF8OnStack = (str) => {
	      var size = lengthBytesUTF8(str) + 1;
	      var ret = stackAlloc(size);
	      stringToUTF8(str, ret, size);
	      return ret;
	    };
	  
	  
	  
	  
	  
	    /**
	     * @param {string|null=} returnType
	     * @param {Array=} argTypes
	     * @param {Arguments|Array=} args
	     * @param {Object=} opts
	     */
	  var ccall = (ident, returnType, argTypes, args, opts) => {
	      // For fast lookup of conversion functions
	      var toC = {
	        'string': (str) => {
	          var ret = 0;
	          if (str !== null && str !== undefined && str !== 0) { // null string
	            // at most 4 bytes per UTF-8 code point, +1 for the trailing '\0'
	            ret = stringToUTF8OnStack(str);
	          }
	          return ret;
	        },
	        'array': (arr) => {
	          var ret = stackAlloc(arr.length);
	          writeArrayToMemory(arr, ret);
	          return ret;
	        }
	      };
	  
	      function convertReturnValue(ret) {
	        if (returnType === 'string') {
	          
	          return UTF8ToString(ret);
	        }
	        if (returnType === 'boolean') return Boolean(ret);
	        return ret;
	      }
	  
	      var func = getCFunc(ident);
	      var cArgs = [];
	      var stack = 0;
	      if (args) {
	        for (var i = 0; i < args.length; i++) {
	          var converter = toC[argTypes[i]];
	          if (converter) {
	            if (stack === 0) stack = stackSave();
	            cArgs[i] = converter(args[i]);
	          } else {
	            cArgs[i] = args[i];
	          }
	        }
	      }
	      var ret = func(...cArgs);
	      function onDone(ret) {
	        if (stack !== 0) stackRestore(stack);
	        return convertReturnValue(ret);
	      }
	  
	      ret = onDone(ret);
	      return ret;
	    };

	  
	  
	    /**
	     * @param {string=} returnType
	     * @param {Array=} argTypes
	     * @param {Object=} opts
	     */
	  var cwrap = (ident, returnType, argTypes, opts) => {
	      // When the function takes numbers and returns a number, we can just return
	      // the original function
	      var numericArgs = !argTypes || argTypes.every((type) => type === 'number' || type === 'boolean');
	      var numericRet = returnType !== 'string';
	      if (numericRet && numericArgs && !opts) {
	        return getCFunc(ident);
	      }
	      return (...args) => ccall(ident, returnType, argTypes, args);
	    };








	  var uleb128Encode = (n, target) => {
	      if (n < 128) {
	        target.push(n);
	      } else {
	        target.push((n % 128) | 128, n >> 7);
	      }
	    };
	  
	  var sigToWasmTypes = (sig) => {
	      var typeNames = {
	        'i': 'i32',
	        'j': 'i64',
	        'f': 'f32',
	        'd': 'f64',
	        'e': 'externref',
	        'p': 'i32',
	      };
	      var type = {
	        parameters: [],
	        results: sig[0] == 'v' ? [] : [typeNames[sig[0]]]
	      };
	      for (var i = 1; i < sig.length; ++i) {
	        type.parameters.push(typeNames[sig[i]]);
	      }
	      return type;
	    };
	  
	  var generateFuncType = (sig, target) => {
	      var sigRet = sig.slice(0, 1);
	      var sigParam = sig.slice(1);
	      var typeCodes = {
	        'i': 0x7f, // i32
	        'p': 0x7f, // i32
	        'j': 0x7e, // i64
	        'f': 0x7d, // f32
	        'd': 0x7c, // f64
	        'e': 0x6f, // externref
	      };
	  
	      // Parameters, length + signatures
	      target.push(0x60 /* form: func */);
	      uleb128Encode(sigParam.length, target);
	      for (var i = 0; i < sigParam.length; ++i) {
	        target.push(typeCodes[sigParam[i]]);
	      }
	  
	      // Return values, length + signatures
	      // With no multi-return in MVP, either 0 (void) or 1 (anything else)
	      if (sigRet == 'v') {
	        target.push(0x00);
	      } else {
	        target.push(0x01, typeCodes[sigRet]);
	      }
	    };
	  var convertJsFunctionToWasm = (func, sig) => {
	  
	      // If the type reflection proposal is available, use the new
	      // "WebAssembly.Function" constructor.
	      // Otherwise, construct a minimal wasm module importing the JS function and
	      // re-exporting it.
	      if (typeof WebAssembly.Function == "function") {
	        return new WebAssembly.Function(sigToWasmTypes(sig), func);
	      }
	  
	      // The module is static, with the exception of the type section, which is
	      // generated based on the signature passed in.
	      var typeSectionBody = [
	        0x01, // count: 1
	      ];
	      generateFuncType(sig, typeSectionBody);
	  
	      // Rest of the module is static
	      var bytes = [
	        0x00, 0x61, 0x73, 0x6d, // magic ("\0asm")
	        0x01, 0x00, 0x00, 0x00, // version: 1
	        0x01, // Type section code
	      ];
	      // Write the overall length of the type section followed by the body
	      uleb128Encode(typeSectionBody.length, bytes);
	      bytes.push(...typeSectionBody);
	  
	      // The rest of the module is static
	      bytes.push(
	        0x02, 0x07, // import section
	          // (import "e" "f" (func 0 (type 0)))
	          0x01, 0x01, 0x65, 0x01, 0x66, 0x00, 0x00,
	        0x07, 0x05, // export section
	          // (export "f" (func 0 (type 0)))
	          0x01, 0x01, 0x66, 0x00, 0x00,
	      );
	  
	      // We can compile this wasm module synchronously because it is very small.
	      // This accepts an import (at "e.f"), that it reroutes to an export (at "f")
	      var module = new WebAssembly.Module(new Uint8Array(bytes));
	      var instance = new WebAssembly.Instance(module, { 'e': { 'f': func } });
	      var wrappedFunc = instance.exports['f'];
	      return wrappedFunc;
	    };
	  
	  var wasmTableMirror = [];
	  
	  var wasmTable;
	  var getWasmTableEntry = (funcPtr) => {
	      var func = wasmTableMirror[funcPtr];
	      if (!func) {
	        if (funcPtr >= wasmTableMirror.length) wasmTableMirror.length = funcPtr + 1;
	        wasmTableMirror[funcPtr] = func = wasmTable.get(funcPtr);
	      }
	      return func;
	    };
	  
	  var updateTableMap = (offset, count) => {
	      if (functionsInTableMap) {
	        for (var i = offset; i < offset + count; i++) {
	          var item = getWasmTableEntry(i);
	          // Ignore null values.
	          if (item) {
	            functionsInTableMap.set(item, i);
	          }
	        }
	      }
	    };
	  
	  var functionsInTableMap;
	  
	  var getFunctionAddress = (func) => {
	      // First, create the map if this is the first use.
	      if (!functionsInTableMap) {
	        functionsInTableMap = new WeakMap();
	        updateTableMap(0, wasmTable.length);
	      }
	      return functionsInTableMap.get(func) || 0;
	    };
	  
	  
	  var freeTableIndexes = [];
	  
	  var getEmptyTableSlot = () => {
	      // Reuse a free index if there is one, otherwise grow.
	      if (freeTableIndexes.length) {
	        return freeTableIndexes.pop();
	      }
	      // Grow the table
	      try {
	        wasmTable.grow(1);
	      } catch (err) {
	        if (!(err instanceof RangeError)) {
	          throw err;
	        }
	        throw 'Unable to grow wasm table. Set ALLOW_TABLE_GROWTH.';
	      }
	      return wasmTable.length - 1;
	    };
	  
	  
	  
	  var setWasmTableEntry = (idx, func) => {
	      wasmTable.set(idx, func);
	      // With ABORT_ON_WASM_EXCEPTIONS wasmTable.get is overridden to return wrapped
	      // functions so we need to call it here to retrieve the potential wrapper correctly
	      // instead of just storing 'func' directly into wasmTableMirror
	      wasmTableMirror[idx] = wasmTable.get(idx);
	    };
	  
	  /** @param {string=} sig */
	  var addFunction = (func, sig) => {
	      // Check if the function is already in the table, to ensure each function
	      // gets a unique index.
	      var rtn = getFunctionAddress(func);
	      if (rtn) {
	        return rtn;
	      }
	  
	      // It's not in the table, add it now.
	  
	      var ret = getEmptyTableSlot();
	  
	      // Set the new value.
	      try {
	        // Attempting to call this with JS function will cause of table.set() to fail
	        setWasmTableEntry(ret, func);
	      } catch (err) {
	        if (!(err instanceof TypeError)) {
	          throw err;
	        }
	        var wrapped = convertJsFunctionToWasm(func, sig);
	        setWasmTableEntry(ret, wrapped);
	      }
	  
	      functionsInTableMap.set(func, ret);
	  
	      return ret;
	    };

	  var handleException = (e) => {
	      // Certain exception types we do not treat as errors since they are used for
	      // internal control flow.
	      // 1. ExitStatus, which is thrown by exit()
	      // 2. "unwind", which is thrown by emscripten_unwind_to_js_event_loop() and others
	      //    that wish to return to JS event loop.
	      if (e instanceof ExitStatus || e == 'unwind') {
	        return EXITSTATUS;
	      }
	      quit_(1, e);
	    };
	  
	  
	  
	  var maybeExit = () => {
	      if (runtimeExited) {
	        return;
	      }
	      if (!keepRuntimeAlive()) {
	        try {
	          _exit(EXITSTATUS);
	        } catch (e) {
	          handleException(e);
	        }
	      }
	    };
	  var callUserCallback = (func) => {
	      if (runtimeExited || ABORT) {
	        return;
	      }
	      try {
	        func();
	        maybeExit();
	      } catch (e) {
	        handleException(e);
	      }
	    };
	  
	  var runtimeKeepalivePush = () => {
	      runtimeKeepaliveCounter += 1;
	    };
	  
	  var runtimeKeepalivePop = () => {
	      runtimeKeepaliveCounter -= 1;
	    };
	  /** @param {number=} timeout */
	  var safeSetTimeout = (func, timeout) => {
	      runtimeKeepalivePush();
	      return setTimeout(() => {
	        runtimeKeepalivePop();
	        callUserCallback(func);
	      }, timeout);
	    };

	  FS.createPreloadedFile = FS_createPreloadedFile;
	  FS.staticInit();Module["FS_createPath"] = FS.createPath;Module["FS_createDataFile"] = FS.createDataFile;Module["FS_createPath"] = FS.createPath;Module["FS_createDataFile"] = FS.createDataFile;Module["FS_createPreloadedFile"] = FS.createPreloadedFile;Module["FS_unlink"] = FS.unlink;Module["FS_createLazyFile"] = FS.createLazyFile;Module["FS_createDevice"] = FS.createDevice;DOTNET.setup({ wasmEnableSIMD: true,wasmEnableEH: true,enableAotProfiler: false, enableDevToolsProfiler: false, enableLogProfiler: false, enableEventPipe: false, runAOTCompilation: false, wasmEnableThreads: false, gitHash: "70751fcf866e05a69b085a8d9e233b5da81aef80", });var wasmImports = {
	  /** @export */
	  __assert_fail: ___assert_fail,
	  /** @export */
	  __syscall_chdir: ___syscall_chdir,
	  /** @export */
	  __syscall_chmod: ___syscall_chmod,
	  /** @export */
	  __syscall_connect: ___syscall_connect,
	  /** @export */
	  __syscall_faccessat: ___syscall_faccessat,
	  /** @export */
	  __syscall_fadvise64: ___syscall_fadvise64,
	  /** @export */
	  __syscall_fchmod: ___syscall_fchmod,
	  /** @export */
	  __syscall_fcntl64: ___syscall_fcntl64,
	  /** @export */
	  __syscall_fstat64: ___syscall_fstat64,
	  /** @export */
	  __syscall_fstatfs64: ___syscall_fstatfs64,
	  /** @export */
	  __syscall_ftruncate64: ___syscall_ftruncate64,
	  /** @export */
	  __syscall_getcwd: ___syscall_getcwd,
	  /** @export */
	  __syscall_getdents64: ___syscall_getdents64,
	  /** @export */
	  __syscall_ioctl: ___syscall_ioctl,
	  /** @export */
	  __syscall_lstat64: ___syscall_lstat64,
	  /** @export */
	  __syscall_mkdirat: ___syscall_mkdirat,
	  /** @export */
	  __syscall_newfstatat: ___syscall_newfstatat,
	  /** @export */
	  __syscall_openat: ___syscall_openat,
	  /** @export */
	  __syscall_readlinkat: ___syscall_readlinkat,
	  /** @export */
	  __syscall_renameat: ___syscall_renameat,
	  /** @export */
	  __syscall_rmdir: ___syscall_rmdir,
	  /** @export */
	  __syscall_sendto: ___syscall_sendto,
	  /** @export */
	  __syscall_socket: ___syscall_socket,
	  /** @export */
	  __syscall_stat64: ___syscall_stat64,
	  /** @export */
	  __syscall_symlink: ___syscall_symlink,
	  /** @export */
	  __syscall_unlinkat: ___syscall_unlinkat,
	  /** @export */
	  __syscall_utimensat: ___syscall_utimensat,
	  /** @export */
	  _emscripten_get_now_is_monotonic: __emscripten_get_now_is_monotonic,
	  /** @export */
	  _gmtime_js: __gmtime_js,
	  /** @export */
	  _localtime_js: __localtime_js,
	  /** @export */
	  _mmap_js: __mmap_js,
	  /** @export */
	  _msync_js: __msync_js,
	  /** @export */
	  _munmap_js: __munmap_js,
	  /** @export */
	  _tzset_js: __tzset_js,
	  /** @export */
	  abort: _abort,
	  /** @export */
	  emscripten_date_now: _emscripten_date_now,
	  /** @export */
	  emscripten_force_exit: _emscripten_force_exit,
	  /** @export */
	  emscripten_get_heap_max: _emscripten_get_heap_max,
	  /** @export */
	  emscripten_get_now: _emscripten_get_now,
	  /** @export */
	  emscripten_get_now_res: _emscripten_get_now_res,
	  /** @export */
	  emscripten_resize_heap: _emscripten_resize_heap,
	  /** @export */
	  environ_get: _environ_get,
	  /** @export */
	  environ_sizes_get: _environ_sizes_get,
	  /** @export */
	  exit: _exit,
	  /** @export */
	  fd_close: _fd_close,
	  /** @export */
	  fd_fdstat_get: _fd_fdstat_get,
	  /** @export */
	  fd_pread: _fd_pread,
	  /** @export */
	  fd_pwrite: _fd_pwrite,
	  /** @export */
	  fd_read: _fd_read,
	  /** @export */
	  fd_seek: _fd_seek,
	  /** @export */
	  fd_sync: _fd_sync,
	  /** @export */
	  fd_write: _fd_write,
	  /** @export */
	  mono_interp_flush_jitcall_queue: _mono_interp_flush_jitcall_queue,
	  /** @export */
	  mono_interp_invoke_wasm_jit_call_trampoline: _mono_interp_invoke_wasm_jit_call_trampoline,
	  /** @export */
	  mono_interp_jit_wasm_entry_trampoline: _mono_interp_jit_wasm_entry_trampoline,
	  /** @export */
	  mono_interp_jit_wasm_jit_call_trampoline: _mono_interp_jit_wasm_jit_call_trampoline,
	  /** @export */
	  mono_interp_record_interp_entry: _mono_interp_record_interp_entry,
	  /** @export */
	  mono_interp_tier_prepare_jiterpreter: _mono_interp_tier_prepare_jiterpreter,
	  /** @export */
	  mono_wasm_bind_js_import_ST: _mono_wasm_bind_js_import_ST,
	  /** @export */
	  mono_wasm_browser_entropy: _mono_wasm_browser_entropy,
	  /** @export */
	  mono_wasm_cancel_promise: _mono_wasm_cancel_promise,
	  /** @export */
	  mono_wasm_console_clear: _mono_wasm_console_clear,
	  /** @export */
	  mono_wasm_free_method_data: _mono_wasm_free_method_data,
	  /** @export */
	  mono_wasm_get_locale_info: _mono_wasm_get_locale_info,
	  /** @export */
	  mono_wasm_invoke_js_function: _mono_wasm_invoke_js_function,
	  /** @export */
	  mono_wasm_invoke_jsimport_ST: _mono_wasm_invoke_jsimport_ST,
	  /** @export */
	  mono_wasm_process_current_pid: _mono_wasm_process_current_pid,
	  /** @export */
	  mono_wasm_release_cs_owned_object: _mono_wasm_release_cs_owned_object,
	  /** @export */
	  mono_wasm_resolve_or_reject_promise: _mono_wasm_resolve_or_reject_promise,
	  /** @export */
	  mono_wasm_schedule_timer: _mono_wasm_schedule_timer,
	  /** @export */
	  mono_wasm_set_entrypoint_breakpoint: _mono_wasm_set_entrypoint_breakpoint,
	  /** @export */
	  mono_wasm_trace_logger: _mono_wasm_trace_logger,
	  /** @export */
	  schedule_background_exec: _schedule_background_exec,
	  /** @export */
	  strftime: _strftime
	};
	var wasmExports = createWasm();
	Module['_mono_wasm_register_root'] = (a0, a1, a2) => (Module['_mono_wasm_register_root'] = wasmExports['mono_wasm_register_root'])(a0, a1, a2);
	Module['_mono_wasm_deregister_root'] = (a0) => (Module['_mono_wasm_deregister_root'] = wasmExports['mono_wasm_deregister_root'])(a0);
	Module['_mono_wasm_add_assembly'] = (a0, a1, a2) => (Module['_mono_wasm_add_assembly'] = wasmExports['mono_wasm_add_assembly'])(a0, a1, a2);
	Module['_mono_wasm_add_satellite_assembly'] = (a0, a1, a2, a3) => (Module['_mono_wasm_add_satellite_assembly'] = wasmExports['mono_wasm_add_satellite_assembly'])(a0, a1, a2, a3);
	Module['_malloc'] = (a0) => (Module['_malloc'] = wasmExports['malloc'])(a0);
	Module['_mono_wasm_setenv'] = (a0, a1) => (Module['_mono_wasm_setenv'] = wasmExports['mono_wasm_setenv'])(a0, a1);
	Module['_mono_wasm_getenv'] = (a0) => (Module['_mono_wasm_getenv'] = wasmExports['mono_wasm_getenv'])(a0);
	Module['_free'] = (a0) => (Module['_free'] = wasmExports['free'])(a0);
	Module['_mono_wasm_load_runtime'] = (a0, a1, a2, a3) => (Module['_mono_wasm_load_runtime'] = wasmExports['mono_wasm_load_runtime'])(a0, a1, a2, a3);
	Module['_mono_wasm_invoke_jsexport'] = (a0, a1) => (Module['_mono_wasm_invoke_jsexport'] = wasmExports['mono_wasm_invoke_jsexport'])(a0, a1);
	Module['_mono_wasm_string_from_utf16_ref'] = (a0, a1, a2) => (Module['_mono_wasm_string_from_utf16_ref'] = wasmExports['mono_wasm_string_from_utf16_ref'])(a0, a1, a2);
	Module['_mono_wasm_exec_regression'] = (a0, a1) => (Module['_mono_wasm_exec_regression'] = wasmExports['mono_wasm_exec_regression'])(a0, a1);
	Module['_mono_wasm_exit'] = (a0) => (Module['_mono_wasm_exit'] = wasmExports['mono_wasm_exit'])(a0);
	var _fflush = (a0) => (_fflush = wasmExports['fflush'])(a0);
	Module['_mono_wasm_set_main_args'] = (a0, a1) => (Module['_mono_wasm_set_main_args'] = wasmExports['mono_wasm_set_main_args'])(a0, a1);
	Module['_mono_wasm_strdup'] = (a0) => (Module['_mono_wasm_strdup'] = wasmExports['mono_wasm_strdup'])(a0);
	Module['_mono_wasm_parse_runtime_options'] = (a0, a1) => (Module['_mono_wasm_parse_runtime_options'] = wasmExports['mono_wasm_parse_runtime_options'])(a0, a1);
	Module['_mono_wasm_intern_string_ref'] = (a0) => (Module['_mono_wasm_intern_string_ref'] = wasmExports['mono_wasm_intern_string_ref'])(a0);
	Module['_mono_wasm_string_get_data_ref'] = (a0, a1, a2, a3) => (Module['_mono_wasm_string_get_data_ref'] = wasmExports['mono_wasm_string_get_data_ref'])(a0, a1, a2, a3);
	Module['_mono_wasm_write_managed_pointer_unsafe'] = (a0, a1) => (Module['_mono_wasm_write_managed_pointer_unsafe'] = wasmExports['mono_wasm_write_managed_pointer_unsafe'])(a0, a1);
	Module['_mono_wasm_copy_managed_pointer'] = (a0, a1) => (Module['_mono_wasm_copy_managed_pointer'] = wasmExports['mono_wasm_copy_managed_pointer'])(a0, a1);
	Module['_mono_wasm_init_finalizer_thread'] = () => (Module['_mono_wasm_init_finalizer_thread'] = wasmExports['mono_wasm_init_finalizer_thread'])();
	Module['_mono_wasm_i52_to_f64'] = (a0, a1) => (Module['_mono_wasm_i52_to_f64'] = wasmExports['mono_wasm_i52_to_f64'])(a0, a1);
	Module['_mono_wasm_u52_to_f64'] = (a0, a1) => (Module['_mono_wasm_u52_to_f64'] = wasmExports['mono_wasm_u52_to_f64'])(a0, a1);
	Module['_mono_wasm_f64_to_u52'] = (a0, a1) => (Module['_mono_wasm_f64_to_u52'] = wasmExports['mono_wasm_f64_to_u52'])(a0, a1);
	Module['_mono_wasm_f64_to_i52'] = (a0, a1) => (Module['_mono_wasm_f64_to_i52'] = wasmExports['mono_wasm_f64_to_i52'])(a0, a1);
	Module['_mono_wasm_method_get_full_name'] = (a0) => (Module['_mono_wasm_method_get_full_name'] = wasmExports['mono_wasm_method_get_full_name'])(a0);
	Module['_mono_wasm_method_get_name'] = (a0) => (Module['_mono_wasm_method_get_name'] = wasmExports['mono_wasm_method_get_name'])(a0);
	Module['_mono_wasm_method_get_name_ex'] = (a0) => (Module['_mono_wasm_method_get_name_ex'] = wasmExports['mono_wasm_method_get_name_ex'])(a0);
	Module['_mono_wasm_get_f32_unaligned'] = (a0) => (Module['_mono_wasm_get_f32_unaligned'] = wasmExports['mono_wasm_get_f32_unaligned'])(a0);
	Module['_mono_wasm_get_f64_unaligned'] = (a0) => (Module['_mono_wasm_get_f64_unaligned'] = wasmExports['mono_wasm_get_f64_unaligned'])(a0);
	Module['_mono_wasm_get_i32_unaligned'] = (a0) => (Module['_mono_wasm_get_i32_unaligned'] = wasmExports['mono_wasm_get_i32_unaligned'])(a0);
	Module['_mono_wasm_is_zero_page_reserved'] = () => (Module['_mono_wasm_is_zero_page_reserved'] = wasmExports['mono_wasm_is_zero_page_reserved'])();
	Module['_mono_wasm_read_as_bool_or_null_unsafe'] = (a0) => (Module['_mono_wasm_read_as_bool_or_null_unsafe'] = wasmExports['mono_wasm_read_as_bool_or_null_unsafe'])(a0);
	Module['_mono_wasm_assembly_load'] = (a0) => (Module['_mono_wasm_assembly_load'] = wasmExports['mono_wasm_assembly_load'])(a0);
	Module['_mono_wasm_assembly_find_class'] = (a0, a1, a2) => (Module['_mono_wasm_assembly_find_class'] = wasmExports['mono_wasm_assembly_find_class'])(a0, a1, a2);
	Module['_mono_wasm_assembly_find_method'] = (a0, a1, a2) => (Module['_mono_wasm_assembly_find_method'] = wasmExports['mono_wasm_assembly_find_method'])(a0, a1, a2);
	Module['_mono_wasm_send_dbg_command_with_parms'] = (a0, a1, a2, a3, a4, a5, a6) => (Module['_mono_wasm_send_dbg_command_with_parms'] = wasmExports['mono_wasm_send_dbg_command_with_parms'])(a0, a1, a2, a3, a4, a5, a6);
	Module['_mono_wasm_send_dbg_command'] = (a0, a1, a2, a3, a4) => (Module['_mono_wasm_send_dbg_command'] = wasmExports['mono_wasm_send_dbg_command'])(a0, a1, a2, a3, a4);
	Module['_mono_jiterp_register_jit_call_thunk'] = (a0, a1) => (Module['_mono_jiterp_register_jit_call_thunk'] = wasmExports['mono_jiterp_register_jit_call_thunk'])(a0, a1);
	Module['_mono_jiterp_stackval_to_data'] = (a0, a1, a2) => (Module['_mono_jiterp_stackval_to_data'] = wasmExports['mono_jiterp_stackval_to_data'])(a0, a1, a2);
	Module['_mono_jiterp_stackval_from_data'] = (a0, a1, a2) => (Module['_mono_jiterp_stackval_from_data'] = wasmExports['mono_jiterp_stackval_from_data'])(a0, a1, a2);
	Module['_mono_jiterp_get_arg_offset'] = (a0, a1, a2) => (Module['_mono_jiterp_get_arg_offset'] = wasmExports['mono_jiterp_get_arg_offset'])(a0, a1, a2);
	Module['_mono_jiterp_overflow_check_i4'] = (a0, a1, a2) => (Module['_mono_jiterp_overflow_check_i4'] = wasmExports['mono_jiterp_overflow_check_i4'])(a0, a1, a2);
	Module['_mono_jiterp_overflow_check_u4'] = (a0, a1, a2) => (Module['_mono_jiterp_overflow_check_u4'] = wasmExports['mono_jiterp_overflow_check_u4'])(a0, a1, a2);
	Module['_mono_jiterp_ld_delegate_method_ptr'] = (a0, a1) => (Module['_mono_jiterp_ld_delegate_method_ptr'] = wasmExports['mono_jiterp_ld_delegate_method_ptr'])(a0, a1);
	Module['_mono_jiterp_interp_entry'] = (a0, a1) => (Module['_mono_jiterp_interp_entry'] = wasmExports['mono_jiterp_interp_entry'])(a0, a1);
	Module['_memset'] = (a0, a1, a2) => (Module['_memset'] = wasmExports['memset'])(a0, a1, a2);
	Module['_fmodf'] = (a0, a1) => (Module['_fmodf'] = wasmExports['fmodf'])(a0, a1);
	Module['_fmod'] = (a0, a1) => (Module['_fmod'] = wasmExports['fmod'])(a0, a1);
	Module['_asin'] = (a0) => (Module['_asin'] = wasmExports['asin'])(a0);
	Module['_asinh'] = (a0) => (Module['_asinh'] = wasmExports['asinh'])(a0);
	Module['_acos'] = (a0) => (Module['_acos'] = wasmExports['acos'])(a0);
	Module['_acosh'] = (a0) => (Module['_acosh'] = wasmExports['acosh'])(a0);
	Module['_atan'] = (a0) => (Module['_atan'] = wasmExports['atan'])(a0);
	Module['_atanh'] = (a0) => (Module['_atanh'] = wasmExports['atanh'])(a0);
	Module['_cos'] = (a0) => (Module['_cos'] = wasmExports['cos'])(a0);
	Module['_cbrt'] = (a0) => (Module['_cbrt'] = wasmExports['cbrt'])(a0);
	Module['_cosh'] = (a0) => (Module['_cosh'] = wasmExports['cosh'])(a0);
	Module['_exp'] = (a0) => (Module['_exp'] = wasmExports['exp'])(a0);
	Module['_log'] = (a0) => (Module['_log'] = wasmExports['log'])(a0);
	Module['_log2'] = (a0) => (Module['_log2'] = wasmExports['log2'])(a0);
	Module['_log10'] = (a0) => (Module['_log10'] = wasmExports['log10'])(a0);
	Module['_sin'] = (a0) => (Module['_sin'] = wasmExports['sin'])(a0);
	Module['_sinh'] = (a0) => (Module['_sinh'] = wasmExports['sinh'])(a0);
	Module['_tan'] = (a0) => (Module['_tan'] = wasmExports['tan'])(a0);
	Module['_tanh'] = (a0) => (Module['_tanh'] = wasmExports['tanh'])(a0);
	Module['_atan2'] = (a0, a1) => (Module['_atan2'] = wasmExports['atan2'])(a0, a1);
	Module['_pow'] = (a0, a1) => (Module['_pow'] = wasmExports['pow'])(a0, a1);
	Module['_fma'] = (a0, a1, a2) => (Module['_fma'] = wasmExports['fma'])(a0, a1, a2);
	Module['_asinf'] = (a0) => (Module['_asinf'] = wasmExports['asinf'])(a0);
	Module['_asinhf'] = (a0) => (Module['_asinhf'] = wasmExports['asinhf'])(a0);
	Module['_acosf'] = (a0) => (Module['_acosf'] = wasmExports['acosf'])(a0);
	Module['_acoshf'] = (a0) => (Module['_acoshf'] = wasmExports['acoshf'])(a0);
	Module['_atanf'] = (a0) => (Module['_atanf'] = wasmExports['atanf'])(a0);
	Module['_atanhf'] = (a0) => (Module['_atanhf'] = wasmExports['atanhf'])(a0);
	Module['_cosf'] = (a0) => (Module['_cosf'] = wasmExports['cosf'])(a0);
	Module['_cbrtf'] = (a0) => (Module['_cbrtf'] = wasmExports['cbrtf'])(a0);
	Module['_coshf'] = (a0) => (Module['_coshf'] = wasmExports['coshf'])(a0);
	Module['_expf'] = (a0) => (Module['_expf'] = wasmExports['expf'])(a0);
	Module['_logf'] = (a0) => (Module['_logf'] = wasmExports['logf'])(a0);
	Module['_log2f'] = (a0) => (Module['_log2f'] = wasmExports['log2f'])(a0);
	Module['_log10f'] = (a0) => (Module['_log10f'] = wasmExports['log10f'])(a0);
	Module['_sinf'] = (a0) => (Module['_sinf'] = wasmExports['sinf'])(a0);
	Module['_sinhf'] = (a0) => (Module['_sinhf'] = wasmExports['sinhf'])(a0);
	Module['_tanf'] = (a0) => (Module['_tanf'] = wasmExports['tanf'])(a0);
	Module['_tanhf'] = (a0) => (Module['_tanhf'] = wasmExports['tanhf'])(a0);
	Module['_atan2f'] = (a0, a1) => (Module['_atan2f'] = wasmExports['atan2f'])(a0, a1);
	Module['_powf'] = (a0, a1) => (Module['_powf'] = wasmExports['powf'])(a0, a1);
	Module['_fmaf'] = (a0, a1, a2) => (Module['_fmaf'] = wasmExports['fmaf'])(a0, a1, a2);
	Module['_mono_jiterp_get_polling_required_address'] = () => (Module['_mono_jiterp_get_polling_required_address'] = wasmExports['mono_jiterp_get_polling_required_address'])();
	Module['_mono_jiterp_prof_enter'] = (a0, a1) => (Module['_mono_jiterp_prof_enter'] = wasmExports['mono_jiterp_prof_enter'])(a0, a1);
	Module['_mono_jiterp_prof_samplepoint'] = (a0, a1) => (Module['_mono_jiterp_prof_samplepoint'] = wasmExports['mono_jiterp_prof_samplepoint'])(a0, a1);
	Module['_mono_jiterp_prof_leave'] = (a0, a1) => (Module['_mono_jiterp_prof_leave'] = wasmExports['mono_jiterp_prof_leave'])(a0, a1);
	Module['_mono_jiterp_do_safepoint'] = (a0, a1) => (Module['_mono_jiterp_do_safepoint'] = wasmExports['mono_jiterp_do_safepoint'])(a0, a1);
	Module['_mono_jiterp_imethod_to_ftnptr'] = (a0) => (Module['_mono_jiterp_imethod_to_ftnptr'] = wasmExports['mono_jiterp_imethod_to_ftnptr'])(a0);
	Module['_mono_jiterp_enum_hasflag'] = (a0, a1, a2, a3) => (Module['_mono_jiterp_enum_hasflag'] = wasmExports['mono_jiterp_enum_hasflag'])(a0, a1, a2, a3);
	Module['_mono_jiterp_get_simd_intrinsic'] = (a0, a1) => (Module['_mono_jiterp_get_simd_intrinsic'] = wasmExports['mono_jiterp_get_simd_intrinsic'])(a0, a1);
	Module['_mono_jiterp_get_simd_opcode'] = (a0, a1) => (Module['_mono_jiterp_get_simd_opcode'] = wasmExports['mono_jiterp_get_simd_opcode'])(a0, a1);
	Module['_mono_jiterp_get_opcode_info'] = (a0, a1) => (Module['_mono_jiterp_get_opcode_info'] = wasmExports['mono_jiterp_get_opcode_info'])(a0, a1);
	Module['_mono_jiterp_placeholder_trace'] = (a0, a1, a2, a3) => (Module['_mono_jiterp_placeholder_trace'] = wasmExports['mono_jiterp_placeholder_trace'])(a0, a1, a2, a3);
	Module['_mono_jiterp_placeholder_jit_call'] = (a0, a1, a2, a3) => (Module['_mono_jiterp_placeholder_jit_call'] = wasmExports['mono_jiterp_placeholder_jit_call'])(a0, a1, a2, a3);
	Module['_mono_jiterp_get_interp_entry_func'] = (a0) => (Module['_mono_jiterp_get_interp_entry_func'] = wasmExports['mono_jiterp_get_interp_entry_func'])(a0);
	Module['_mono_jiterp_is_enabled'] = () => (Module['_mono_jiterp_is_enabled'] = wasmExports['mono_jiterp_is_enabled'])();
	Module['_mono_jiterp_encode_leb64_ref'] = (a0, a1, a2) => (Module['_mono_jiterp_encode_leb64_ref'] = wasmExports['mono_jiterp_encode_leb64_ref'])(a0, a1, a2);
	Module['_mono_jiterp_encode_leb52'] = (a0, a1, a2) => (Module['_mono_jiterp_encode_leb52'] = wasmExports['mono_jiterp_encode_leb52'])(a0, a1, a2);
	Module['_mono_jiterp_encode_leb_signed_boundary'] = (a0, a1, a2) => (Module['_mono_jiterp_encode_leb_signed_boundary'] = wasmExports['mono_jiterp_encode_leb_signed_boundary'])(a0, a1, a2);
	Module['_mono_jiterp_increase_entry_count'] = (a0) => (Module['_mono_jiterp_increase_entry_count'] = wasmExports['mono_jiterp_increase_entry_count'])(a0);
	Module['_mono_jiterp_object_unbox'] = (a0) => (Module['_mono_jiterp_object_unbox'] = wasmExports['mono_jiterp_object_unbox'])(a0);
	Module['_mono_jiterp_type_is_byref'] = (a0) => (Module['_mono_jiterp_type_is_byref'] = wasmExports['mono_jiterp_type_is_byref'])(a0);
	Module['_mono_jiterp_value_copy'] = (a0, a1, a2) => (Module['_mono_jiterp_value_copy'] = wasmExports['mono_jiterp_value_copy'])(a0, a1, a2);
	Module['_mono_jiterp_try_newobj_inlined'] = (a0, a1) => (Module['_mono_jiterp_try_newobj_inlined'] = wasmExports['mono_jiterp_try_newobj_inlined'])(a0, a1);
	Module['_mono_jiterp_try_newstr'] = (a0, a1) => (Module['_mono_jiterp_try_newstr'] = wasmExports['mono_jiterp_try_newstr'])(a0, a1);
	Module['_mono_jiterp_try_newarr'] = (a0, a1, a2) => (Module['_mono_jiterp_try_newarr'] = wasmExports['mono_jiterp_try_newarr'])(a0, a1, a2);
	Module['_mono_jiterp_gettype_ref'] = (a0, a1) => (Module['_mono_jiterp_gettype_ref'] = wasmExports['mono_jiterp_gettype_ref'])(a0, a1);
	Module['_mono_jiterp_has_parent_fast'] = (a0, a1) => (Module['_mono_jiterp_has_parent_fast'] = wasmExports['mono_jiterp_has_parent_fast'])(a0, a1);
	Module['_mono_jiterp_implements_interface'] = (a0, a1) => (Module['_mono_jiterp_implements_interface'] = wasmExports['mono_jiterp_implements_interface'])(a0, a1);
	Module['_mono_jiterp_is_special_interface'] = (a0) => (Module['_mono_jiterp_is_special_interface'] = wasmExports['mono_jiterp_is_special_interface'])(a0);
	Module['_mono_jiterp_implements_special_interface'] = (a0, a1, a2) => (Module['_mono_jiterp_implements_special_interface'] = wasmExports['mono_jiterp_implements_special_interface'])(a0, a1, a2);
	Module['_mono_jiterp_cast_v2'] = (a0, a1, a2, a3) => (Module['_mono_jiterp_cast_v2'] = wasmExports['mono_jiterp_cast_v2'])(a0, a1, a2, a3);
	Module['_mono_jiterp_localloc'] = (a0, a1, a2) => (Module['_mono_jiterp_localloc'] = wasmExports['mono_jiterp_localloc'])(a0, a1, a2);
	Module['_mono_jiterp_ldtsflda'] = (a0, a1) => (Module['_mono_jiterp_ldtsflda'] = wasmExports['mono_jiterp_ldtsflda'])(a0, a1);
	Module['_mono_jiterp_box_ref'] = (a0, a1, a2, a3) => (Module['_mono_jiterp_box_ref'] = wasmExports['mono_jiterp_box_ref'])(a0, a1, a2, a3);
	Module['_mono_jiterp_conv'] = (a0, a1, a2) => (Module['_mono_jiterp_conv'] = wasmExports['mono_jiterp_conv'])(a0, a1, a2);
	Module['_mono_jiterp_relop_fp'] = (a0, a1, a2) => (Module['_mono_jiterp_relop_fp'] = wasmExports['mono_jiterp_relop_fp'])(a0, a1, a2);
	Module['_mono_jiterp_get_size_of_stackval'] = () => (Module['_mono_jiterp_get_size_of_stackval'] = wasmExports['mono_jiterp_get_size_of_stackval'])();
	Module['_mono_jiterp_type_get_raw_value_size'] = (a0) => (Module['_mono_jiterp_type_get_raw_value_size'] = wasmExports['mono_jiterp_type_get_raw_value_size'])(a0);
	Module['_mono_jiterp_trace_bailout'] = (a0) => (Module['_mono_jiterp_trace_bailout'] = wasmExports['mono_jiterp_trace_bailout'])(a0);
	Module['_mono_jiterp_get_trace_bailout_count'] = (a0) => (Module['_mono_jiterp_get_trace_bailout_count'] = wasmExports['mono_jiterp_get_trace_bailout_count'])(a0);
	Module['_mono_jiterp_adjust_abort_count'] = (a0, a1) => (Module['_mono_jiterp_adjust_abort_count'] = wasmExports['mono_jiterp_adjust_abort_count'])(a0, a1);
	Module['_mono_jiterp_interp_entry_prologue'] = (a0, a1) => (Module['_mono_jiterp_interp_entry_prologue'] = wasmExports['mono_jiterp_interp_entry_prologue'])(a0, a1);
	Module['_mono_jiterp_get_opcode_value_table_entry'] = (a0) => (Module['_mono_jiterp_get_opcode_value_table_entry'] = wasmExports['mono_jiterp_get_opcode_value_table_entry'])(a0);
	Module['_mono_jiterp_get_trace_hit_count'] = (a0) => (Module['_mono_jiterp_get_trace_hit_count'] = wasmExports['mono_jiterp_get_trace_hit_count'])(a0);
	Module['_mono_jiterp_parse_option'] = (a0) => (Module['_mono_jiterp_parse_option'] = wasmExports['mono_jiterp_parse_option'])(a0);
	Module['_mono_jiterp_get_options_version'] = () => (Module['_mono_jiterp_get_options_version'] = wasmExports['mono_jiterp_get_options_version'])();
	Module['_mono_jiterp_get_options_as_json'] = () => (Module['_mono_jiterp_get_options_as_json'] = wasmExports['mono_jiterp_get_options_as_json'])();
	Module['_mono_jiterp_get_option_as_int'] = (a0) => (Module['_mono_jiterp_get_option_as_int'] = wasmExports['mono_jiterp_get_option_as_int'])(a0);
	Module['_mono_jiterp_object_has_component_size'] = (a0) => (Module['_mono_jiterp_object_has_component_size'] = wasmExports['mono_jiterp_object_has_component_size'])(a0);
	Module['_mono_jiterp_get_hashcode'] = (a0) => (Module['_mono_jiterp_get_hashcode'] = wasmExports['mono_jiterp_get_hashcode'])(a0);
	Module['_mono_jiterp_try_get_hashcode'] = (a0) => (Module['_mono_jiterp_try_get_hashcode'] = wasmExports['mono_jiterp_try_get_hashcode'])(a0);
	Module['_mono_jiterp_get_signature_has_this'] = (a0) => (Module['_mono_jiterp_get_signature_has_this'] = wasmExports['mono_jiterp_get_signature_has_this'])(a0);
	Module['_mono_jiterp_get_signature_return_type'] = (a0) => (Module['_mono_jiterp_get_signature_return_type'] = wasmExports['mono_jiterp_get_signature_return_type'])(a0);
	Module['_mono_jiterp_get_signature_param_count'] = (a0) => (Module['_mono_jiterp_get_signature_param_count'] = wasmExports['mono_jiterp_get_signature_param_count'])(a0);
	Module['_mono_jiterp_get_signature_params'] = (a0) => (Module['_mono_jiterp_get_signature_params'] = wasmExports['mono_jiterp_get_signature_params'])(a0);
	Module['_mono_jiterp_type_to_ldind'] = (a0) => (Module['_mono_jiterp_type_to_ldind'] = wasmExports['mono_jiterp_type_to_ldind'])(a0);
	Module['_mono_jiterp_type_to_stind'] = (a0) => (Module['_mono_jiterp_type_to_stind'] = wasmExports['mono_jiterp_type_to_stind'])(a0);
	Module['_mono_jiterp_get_array_rank'] = (a0, a1) => (Module['_mono_jiterp_get_array_rank'] = wasmExports['mono_jiterp_get_array_rank'])(a0, a1);
	Module['_mono_jiterp_get_array_element_size'] = (a0, a1) => (Module['_mono_jiterp_get_array_element_size'] = wasmExports['mono_jiterp_get_array_element_size'])(a0, a1);
	Module['_mono_jiterp_set_object_field'] = (a0, a1, a2, a3) => (Module['_mono_jiterp_set_object_field'] = wasmExports['mono_jiterp_set_object_field'])(a0, a1, a2, a3);
	Module['_mono_jiterp_debug_count'] = () => (Module['_mono_jiterp_debug_count'] = wasmExports['mono_jiterp_debug_count'])();
	Module['_mono_jiterp_stelem_ref'] = (a0, a1, a2) => (Module['_mono_jiterp_stelem_ref'] = wasmExports['mono_jiterp_stelem_ref'])(a0, a1, a2);
	Module['_mono_jiterp_get_member_offset'] = (a0) => (Module['_mono_jiterp_get_member_offset'] = wasmExports['mono_jiterp_get_member_offset'])(a0);
	Module['_mono_jiterp_get_counter'] = (a0) => (Module['_mono_jiterp_get_counter'] = wasmExports['mono_jiterp_get_counter'])(a0);
	Module['_mono_jiterp_modify_counter'] = (a0, a1) => (Module['_mono_jiterp_modify_counter'] = wasmExports['mono_jiterp_modify_counter'])(a0, a1);
	Module['_mono_jiterp_write_number_unaligned'] = (a0, a1, a2) => (Module['_mono_jiterp_write_number_unaligned'] = wasmExports['mono_jiterp_write_number_unaligned'])(a0, a1, a2);
	Module['_mono_jiterp_get_rejected_trace_count'] = () => (Module['_mono_jiterp_get_rejected_trace_count'] = wasmExports['mono_jiterp_get_rejected_trace_count'])();
	Module['_mono_jiterp_boost_back_branch_target'] = (a0) => (Module['_mono_jiterp_boost_back_branch_target'] = wasmExports['mono_jiterp_boost_back_branch_target'])(a0);
	Module['_mono_jiterp_is_imethod_var_address_taken'] = (a0, a1) => (Module['_mono_jiterp_is_imethod_var_address_taken'] = wasmExports['mono_jiterp_is_imethod_var_address_taken'])(a0, a1);
	Module['_mono_jiterp_initialize_table'] = (a0, a1, a2) => (Module['_mono_jiterp_initialize_table'] = wasmExports['mono_jiterp_initialize_table'])(a0, a1, a2);
	Module['_mono_jiterp_allocate_table_entry'] = (a0) => (Module['_mono_jiterp_allocate_table_entry'] = wasmExports['mono_jiterp_allocate_table_entry'])(a0);
	Module['_mono_jiterp_tlqueue_next'] = (a0) => (Module['_mono_jiterp_tlqueue_next'] = wasmExports['mono_jiterp_tlqueue_next'])(a0);
	Module['_mono_jiterp_tlqueue_add'] = (a0, a1) => (Module['_mono_jiterp_tlqueue_add'] = wasmExports['mono_jiterp_tlqueue_add'])(a0, a1);
	Module['_mono_jiterp_tlqueue_clear'] = (a0) => (Module['_mono_jiterp_tlqueue_clear'] = wasmExports['mono_jiterp_tlqueue_clear'])(a0);
	Module['_mono_interp_pgo_load_table'] = (a0, a1) => (Module['_mono_interp_pgo_load_table'] = wasmExports['mono_interp_pgo_load_table'])(a0, a1);
	Module['_mono_interp_pgo_save_table'] = (a0, a1) => (Module['_mono_interp_pgo_save_table'] = wasmExports['mono_interp_pgo_save_table'])(a0, a1);
	Module['_mono_llvm_cpp_catch_exception'] = (a0, a1, a2) => (Module['_mono_llvm_cpp_catch_exception'] = wasmExports['mono_llvm_cpp_catch_exception'])(a0, a1, a2);
	Module['_mono_jiterp_begin_catch'] = (a0) => (Module['_mono_jiterp_begin_catch'] = wasmExports['mono_jiterp_begin_catch'])(a0);
	Module['_mono_jiterp_end_catch'] = () => (Module['_mono_jiterp_end_catch'] = wasmExports['mono_jiterp_end_catch'])();
	Module['_sbrk'] = (a0) => (Module['_sbrk'] = wasmExports['sbrk'])(a0);
	Module['_posix_memalign'] = (a0, a1, a2) => (Module['_posix_memalign'] = wasmExports['posix_memalign'])(a0, a1, a2);
	Module['_mono_background_exec'] = () => (Module['_mono_background_exec'] = wasmExports['mono_background_exec'])();
	Module['_mono_wasm_ds_exec'] = () => (Module['_mono_wasm_ds_exec'] = wasmExports['mono_wasm_ds_exec'])();
	Module['_mono_wasm_gc_lock'] = () => (Module['_mono_wasm_gc_lock'] = wasmExports['mono_wasm_gc_lock'])();
	Module['_mono_wasm_gc_unlock'] = () => (Module['_mono_wasm_gc_unlock'] = wasmExports['mono_wasm_gc_unlock'])();
	Module['_mono_print_method_from_ip'] = (a0) => (Module['_mono_print_method_from_ip'] = wasmExports['mono_print_method_from_ip'])(a0);
	Module['_mono_wasm_execute_timer'] = () => (Module['_mono_wasm_execute_timer'] = wasmExports['mono_wasm_execute_timer'])();
	Module['_mono_wasm_load_icu_data'] = (a0) => (Module['_mono_wasm_load_icu_data'] = wasmExports['mono_wasm_load_icu_data'])(a0);
	var _ntohs = Module['_ntohs'] = (a0) => (_ntohs = Module['_ntohs'] = wasmExports['ntohs'])(a0);
	var _htons = Module['_htons'] = (a0) => (_htons = Module['_htons'] = wasmExports['htons'])(a0);
	var ___funcs_on_exit = () => (___funcs_on_exit = wasmExports['__funcs_on_exit'])();
	var _emscripten_builtin_memalign = (a0, a1) => (_emscripten_builtin_memalign = wasmExports['emscripten_builtin_memalign'])(a0, a1);
	Module['_memalign'] = (a0, a1) => (Module['_memalign'] = wasmExports['memalign'])(a0, a1);
	var ___trap = () => (___trap = wasmExports['__trap'])();
	var stackSave = Module['stackSave'] = () => (stackSave = Module['stackSave'] = wasmExports['stackSave'])();
	var stackRestore = Module['stackRestore'] = (a0) => (stackRestore = Module['stackRestore'] = wasmExports['stackRestore'])(a0);
	var stackAlloc = Module['stackAlloc'] = (a0) => (stackAlloc = Module['stackAlloc'] = wasmExports['stackAlloc'])(a0);


	// include: postamble.js
	// === Auto-generated postamble setup entry stuff ===

	Module['addRunDependency'] = addRunDependency;
	Module['removeRunDependency'] = removeRunDependency;
	Module['FS_createPath'] = FS.createPath;
	Module['FS_createLazyFile'] = FS.createLazyFile;
	Module['FS_createDevice'] = FS.createDevice;
	Module['out'] = out;
	Module['err'] = err;
	Module['abort'] = abort;
	Module['wasmExports'] = wasmExports;
	Module['runtimeKeepalivePush'] = runtimeKeepalivePush;
	Module['runtimeKeepalivePop'] = runtimeKeepalivePop;
	Module['maybeExit'] = maybeExit;
	Module['ccall'] = ccall;
	Module['cwrap'] = cwrap;
	Module['addFunction'] = addFunction;
	Module['setValue'] = setValue;
	Module['getValue'] = getValue;
	Module['UTF8ArrayToString'] = UTF8ArrayToString;
	Module['UTF8ToString'] = UTF8ToString;
	Module['stringToUTF8Array'] = stringToUTF8Array;
	Module['lengthBytesUTF8'] = lengthBytesUTF8;
	Module['safeSetTimeout'] = safeSetTimeout;
	Module['FS_createPreloadedFile'] = FS.createPreloadedFile;
	Module['FS'] = FS;
	Module['FS_createDataFile'] = FS.createDataFile;
	Module['FS_unlink'] = FS.unlink;


	var calledRun;

	dependenciesFulfilled = function runCaller() {
	  // If run has never been called, and we should call run (INVOKE_RUN is true, and Module.noInitialRun is not false)
	  if (!calledRun) run();
	  if (!calledRun) dependenciesFulfilled = runCaller; // try this again later, after new deps are fulfilled
	};

	function run() {

	  if (runDependencies > 0) {
	    return;
	  }

	  preRun();

	  // a preRun added a dependency, run will be called later
	  if (runDependencies > 0) {
	    return;
	  }

	  function doRun() {
	    // run may have just been called through dependencies being fulfilled just in this very frame,
	    // or while the async setStatus time below was happening
	    if (calledRun) return;
	    calledRun = true;
	    Module['calledRun'] = true;

	    if (ABORT) return;

	    initRuntime();

	    readyPromiseResolve(Module);
	    if (Module['onRuntimeInitialized']) Module['onRuntimeInitialized']();

	    postRun();
	  }

	  if (Module['setStatus']) {
	    Module['setStatus']('Running...');
	    setTimeout(function() {
	      setTimeout(function() {
	        Module['setStatus']('');
	      }, 1);
	      doRun();
	    }, 1);
	  } else
	  {
	    doRun();
	  }
	}

	if (Module['preInit']) {
	  if (typeof Module['preInit'] == 'function') Module['preInit'] = [Module['preInit']];
	  while (Module['preInit'].length > 0) {
	    Module['preInit'].pop()();
	  }
	}

	run();

	// end include: postamble.js



	  return moduleArg.ready
	}
	);
	})();
	var createDotnetRuntime_default = createDotnetRuntime;
	var fetch$1 = fetch$1 || undefined; var _nativeModuleLoaded = false;

	var dotnet_native_x19xkhmd7d_js = /*#__PURE__*/Object.freeze({
		__proto__: null,
		default: createDotnetRuntime_default
	});

	var dotnet_native_nhn7e3q2v5_wasm = new URL("_framework/dotnet.native.nhn7e3q2v5.wasm", __spawnjsBundleUrl).href;

	var icudt_CJK_tjcz0u77k5_dat = new URL("_framework/icudt_CJK.tjcz0u77k5.dat", __spawnjsBundleUrl).href;

	var icudt_EFIGS_tptq2av103_dat = new URL("_framework/icudt_EFIGS.tptq2av103.dat", __spawnjsBundleUrl).href;

	var icudt_no_CJK_lfu7j35m59_dat = new URL("_framework/icudt_no_CJK.lfu7j35m59.dat", __spawnjsBundleUrl).href;

	var System_Private_CoreLib_awh1m45xga_wasm = new URL("_framework/System.Private.CoreLib.awh1m45xga.wasm", __spawnjsBundleUrl).href;

	var System_Runtime_InteropServices_JavaScript_i46ak2ioi2_wasm = new URL("_framework/System.Runtime.InteropServices.JavaScript.i46ak2ioi2.wasm", __spawnjsBundleUrl).href;

	var BouncyCastle_Cryptography_6qnbenkd0k_wasm = new URL("_framework/BouncyCastle.Cryptography.6qnbenkd0k.wasm", __spawnjsBundleUrl).href;

	var Concentus_17t2e6w7vi_wasm = new URL("_framework/Concentus.17t2e6w7vi.wasm", __spawnjsBundleUrl).href;

	var DnsClient_7sic17ztch_wasm = new URL("_framework/DnsClient.7sic17ztch.wasm", __spawnjsBundleUrl).href;

	var ILGPU_Algorithms_aq691gxfjs_wasm = new URL("_framework/ILGPU.Algorithms.aq691gxfjs.wasm", __spawnjsBundleUrl).href;

	var ILGPU_liup4d8tw6_wasm = new URL("_framework/ILGPU.liup4d8tw6.wasm", __spawnjsBundleUrl).href;

	var Microsoft_AspNetCore_Authorization_xxc1yudev3_wasm = new URL("_framework/Microsoft.AspNetCore.Authorization.xxc1yudev3.wasm", __spawnjsBundleUrl).href;

	var Microsoft_AspNetCore_Components_528v0zo5nb_wasm = new URL("_framework/Microsoft.AspNetCore.Components.528v0zo5nb.wasm", __spawnjsBundleUrl).href;

	var Microsoft_AspNetCore_Components_Forms_yd83w6ix6d_wasm = new URL("_framework/Microsoft.AspNetCore.Components.Forms.yd83w6ix6d.wasm", __spawnjsBundleUrl).href;

	var Microsoft_AspNetCore_Components_Web_dfn3zmx451_wasm = new URL("_framework/Microsoft.AspNetCore.Components.Web.dfn3zmx451.wasm", __spawnjsBundleUrl).href;

	var Microsoft_AspNetCore_Metadata_j1qwbzpw1e_wasm = new URL("_framework/Microsoft.AspNetCore.Metadata.j1qwbzpw1e.wasm", __spawnjsBundleUrl).href;

	var Microsoft_CSharp_b8jz1m7w4f_wasm = new URL("_framework/Microsoft.CSharp.b8jz1m7w4f.wasm", __spawnjsBundleUrl).href;

	var Microsoft_Extensions_Configuration_Abstractions_rz61i9n0vm_wasm = new URL("_framework/Microsoft.Extensions.Configuration.Abstractions.rz61i9n0vm.wasm", __spawnjsBundleUrl).href;

	var Microsoft_Extensions_Configuration_Binder_l8q8pcvfk3_wasm = new URL("_framework/Microsoft.Extensions.Configuration.Binder.l8q8pcvfk3.wasm", __spawnjsBundleUrl).href;

	var Microsoft_Extensions_Configuration_pbespk3kwy_wasm = new URL("_framework/Microsoft.Extensions.Configuration.pbespk3kwy.wasm", __spawnjsBundleUrl).href;

	var Microsoft_Extensions_DependencyInjection_1csp6fbkqw_wasm = new URL("_framework/Microsoft.Extensions.DependencyInjection.1csp6fbkqw.wasm", __spawnjsBundleUrl).href;

	var Microsoft_Extensions_DependencyInjection_Abstractions_l8x20pxlu9_wasm = new URL("_framework/Microsoft.Extensions.DependencyInjection.Abstractions.l8x20pxlu9.wasm", __spawnjsBundleUrl).href;

	var Microsoft_Extensions_Diagnostics_Abstractions_01a6aa5zda_wasm = new URL("_framework/Microsoft.Extensions.Diagnostics.Abstractions.01a6aa5zda.wasm", __spawnjsBundleUrl).href;

	var Microsoft_Extensions_Diagnostics_ep0tnwd7if_wasm = new URL("_framework/Microsoft.Extensions.Diagnostics.ep0tnwd7if.wasm", __spawnjsBundleUrl).href;

	var Microsoft_Extensions_Logging_Abstractions_69x9xebsap_wasm = new URL("_framework/Microsoft.Extensions.Logging.Abstractions.69x9xebsap.wasm", __spawnjsBundleUrl).href;

	var Microsoft_Extensions_Options_ConfigurationExtensions_3u6f83r13d_wasm = new URL("_framework/Microsoft.Extensions.Options.ConfigurationExtensions.3u6f83r13d.wasm", __spawnjsBundleUrl).href;

	var Microsoft_Extensions_Options_z1ujt50edq_wasm = new URL("_framework/Microsoft.Extensions.Options.z1ujt50edq.wasm", __spawnjsBundleUrl).href;

	var Microsoft_Extensions_Primitives_j6600wovde_wasm = new URL("_framework/Microsoft.Extensions.Primitives.j6600wovde.wasm", __spawnjsBundleUrl).href;

	var Microsoft_Extensions_Validation_2jmbnugzqz_wasm = new URL("_framework/Microsoft.Extensions.Validation.2jmbnugzqz.wasm", __spawnjsBundleUrl).href;

	var Microsoft_JSInterop_zf31lz53tp_wasm = new URL("_framework/Microsoft.JSInterop.zf31lz53tp.wasm", __spawnjsBundleUrl).href;

	var Microsoft_VisualBasic_Core_2gvbq980qx_wasm = new URL("_framework/Microsoft.VisualBasic.Core.2gvbq980qx.wasm", __spawnjsBundleUrl).href;

	var Microsoft_VisualBasic_g77qnw0nxo_wasm = new URL("_framework/Microsoft.VisualBasic.g77qnw0nxo.wasm", __spawnjsBundleUrl).href;

	var Microsoft_Win32_Primitives_306holwey4_wasm = new URL("_framework/Microsoft.Win32.Primitives.306holwey4.wasm", __spawnjsBundleUrl).href;

	var Microsoft_Win32_Registry_aklutgaz6n_wasm = new URL("_framework/Microsoft.Win32.Registry.aklutgaz6n.wasm", __spawnjsBundleUrl).href;

	var SIPSorcery_jha01pq9ac_wasm = new URL("_framework/SIPSorcery.jha01pq9ac.wasm", __spawnjsBundleUrl).href;

	var SIPSorceryMedia_Abstractions_evfg4tvmuu_wasm = new URL("_framework/SIPSorceryMedia.Abstractions.evfg4tvmuu.wasm", __spawnjsBundleUrl).href;

	var SpawnDev_AI_7j11p4c0zu_wasm = new URL("_framework/SpawnDev.AI.7j11p4c0zu.wasm", __spawnjsBundleUrl).href;

	var SpawnDev_AI_Demo_27wuyoy7dj_wasm = new URL("_framework/SpawnDev.AI.Demo.27wuyoy7dj.wasm", __spawnjsBundleUrl).href;

	var SpawnDev_AI_Server_cpklttetng_wasm = new URL("_framework/SpawnDev.AI.Server.cpklttetng.wasm", __spawnjsBundleUrl).href;

	var SpawnDev_AsyncFileSystem_mw69p8v9lf_wasm = new URL("_framework/SpawnDev.AsyncFileSystem.mw69p8v9lf.wasm", __spawnjsBundleUrl).href;

	var SpawnDev_BackgroundServices_1yeryblw74_wasm = new URL("_framework/SpawnDev.BackgroundServices.1yeryblw74.wasm", __spawnjsBundleUrl).href;

	var SpawnDev_ILGPU_ML_Kernels_1g693nxivg_wasm = new URL("_framework/SpawnDev.ILGPU.ML.Kernels.1g693nxivg.wasm", __spawnjsBundleUrl).href;

	var SpawnDev_ILGPU_ML_gnd25pytoy_wasm = new URL("_framework/SpawnDev.ILGPU.ML.gnd25pytoy.wasm", __spawnjsBundleUrl).href;

	var SpawnDev_ILGPU_r2kw1a2uqk_wasm = new URL("_framework/SpawnDev.ILGPU.r2kw1a2uqk.wasm", __spawnjsBundleUrl).href;

	var SpawnDev_MultiMedia_vnqy8zfw0y_wasm = new URL("_framework/SpawnDev.MultiMedia.vnqy8zfw0y.wasm", __spawnjsBundleUrl).href;

	var SpawnDev_Phonemizer_14wgzuo4bh_wasm = new URL("_framework/SpawnDev.Phonemizer.14wgzuo4bh.wasm", __spawnjsBundleUrl).href;

	var SpawnDev_RTC_g7mo8nj1cx_wasm = new URL("_framework/SpawnDev.RTC.g7mo8nj1cx.wasm", __spawnjsBundleUrl).href;

	var SpawnDev_Reachy_Browser_ypekdfyuoq_wasm = new URL("_framework/SpawnDev.Reachy.Browser.ypekdfyuoq.wasm", __spawnjsBundleUrl).href;

	var SpawnDev_Reachy_dkqcij70dh_wasm = new URL("_framework/SpawnDev.Reachy.dkqcij70dh.wasm", __spawnjsBundleUrl).href;

	var SpawnDev_SpawnJS_Cryptography_p1nnxceh4d_wasm = new URL("_framework/SpawnDev.SpawnJS.Cryptography.p1nnxceh4d.wasm", __spawnjsBundleUrl).href;

	var SpawnDev_SpawnJS_RazorRenderer_g9225apikm_wasm = new URL("_framework/SpawnDev.SpawnJS.RazorRenderer.g9225apikm.wasm", __spawnjsBundleUrl).href;

	var SpawnDev_SpawnJS_WebWorkers_ei7q050dgs_wasm = new URL("_framework/SpawnDev.SpawnJS.WebWorkers.ei7q050dgs.wasm", __spawnjsBundleUrl).href;

	var SpawnDev_SpawnJS_dz0e90aa2b_wasm = new URL("_framework/SpawnDev.SpawnJS.dz0e90aa2b.wasm", __spawnjsBundleUrl).href;

	var System_5pltsfh7d6_wasm = new URL("_framework/System.5pltsfh7d6.wasm", __spawnjsBundleUrl).href;

	var System_AppContext_1qn44uok8u_wasm = new URL("_framework/System.AppContext.1qn44uok8u.wasm", __spawnjsBundleUrl).href;

	var System_Buffers_ktd3c43b6t_wasm = new URL("_framework/System.Buffers.ktd3c43b6t.wasm", __spawnjsBundleUrl).href;

	var System_Collections_Concurrent_0d1qshk5dy_wasm = new URL("_framework/System.Collections.Concurrent.0d1qshk5dy.wasm", __spawnjsBundleUrl).href;

	var System_Collections_Immutable_yhvlwp7p5r_wasm = new URL("_framework/System.Collections.Immutable.yhvlwp7p5r.wasm", __spawnjsBundleUrl).href;

	var System_Collections_NonGeneric_xa8d15t1l9_wasm = new URL("_framework/System.Collections.NonGeneric.xa8d15t1l9.wasm", __spawnjsBundleUrl).href;

	var System_Collections_Specialized_ox0kp3vabs_wasm = new URL("_framework/System.Collections.Specialized.ox0kp3vabs.wasm", __spawnjsBundleUrl).href;

	var System_Collections_ud0baarrgg_wasm = new URL("_framework/System.Collections.ud0baarrgg.wasm", __spawnjsBundleUrl).href;

	var System_ComponentModel_Annotations_vt9rn5vi5g_wasm = new URL("_framework/System.ComponentModel.Annotations.vt9rn5vi5g.wasm", __spawnjsBundleUrl).href;

	var System_ComponentModel_DataAnnotations_qpeniwtcbd_wasm = new URL("_framework/System.ComponentModel.DataAnnotations.qpeniwtcbd.wasm", __spawnjsBundleUrl).href;

	var System_ComponentModel_EventBasedAsync_dx61es99k0_wasm = new URL("_framework/System.ComponentModel.EventBasedAsync.dx61es99k0.wasm", __spawnjsBundleUrl).href;

	var System_ComponentModel_Primitives_cik0bl0eub_wasm = new URL("_framework/System.ComponentModel.Primitives.cik0bl0eub.wasm", __spawnjsBundleUrl).href;

	var System_ComponentModel_TypeConverter_7k1huilazh_wasm = new URL("_framework/System.ComponentModel.TypeConverter.7k1huilazh.wasm", __spawnjsBundleUrl).href;

	var System_ComponentModel_zdo4chxn24_wasm = new URL("_framework/System.ComponentModel.zdo4chxn24.wasm", __spawnjsBundleUrl).href;

	var System_Configuration_73f4j1sq0f_wasm = new URL("_framework/System.Configuration.73f4j1sq0f.wasm", __spawnjsBundleUrl).href;

	var System_Console_3f2zoque7h_wasm = new URL("_framework/System.Console.3f2zoque7h.wasm", __spawnjsBundleUrl).href;

	var System_Core_a15ponqgc4_wasm = new URL("_framework/System.Core.a15ponqgc4.wasm", __spawnjsBundleUrl).href;

	var System_Data_Common_m32xofula9_wasm = new URL("_framework/System.Data.Common.m32xofula9.wasm", __spawnjsBundleUrl).href;

	var System_Data_DataSetExtensions_qbadmiibeb_wasm = new URL("_framework/System.Data.DataSetExtensions.qbadmiibeb.wasm", __spawnjsBundleUrl).href;

	var System_Data_agirrkfzza_wasm = new URL("_framework/System.Data.agirrkfzza.wasm", __spawnjsBundleUrl).href;

	var System_Diagnostics_Contracts_m1pum4dyqw_wasm = new URL("_framework/System.Diagnostics.Contracts.m1pum4dyqw.wasm", __spawnjsBundleUrl).href;

	var System_Diagnostics_Debug_ic83vvzn24_wasm = new URL("_framework/System.Diagnostics.Debug.ic83vvzn24.wasm", __spawnjsBundleUrl).href;

	var System_Diagnostics_DiagnosticSource_6yaz592kg9_wasm = new URL("_framework/System.Diagnostics.DiagnosticSource.6yaz592kg9.wasm", __spawnjsBundleUrl).href;

	var System_Diagnostics_FileVersionInfo_d1jwx2admk_wasm = new URL("_framework/System.Diagnostics.FileVersionInfo.d1jwx2admk.wasm", __spawnjsBundleUrl).href;

	var System_Diagnostics_Process_9euxpb12me_wasm = new URL("_framework/System.Diagnostics.Process.9euxpb12me.wasm", __spawnjsBundleUrl).href;

	var System_Diagnostics_StackTrace_6baa7nuvpp_wasm = new URL("_framework/System.Diagnostics.StackTrace.6baa7nuvpp.wasm", __spawnjsBundleUrl).href;

	var System_Diagnostics_TextWriterTraceListener_cdnt50v9os_wasm = new URL("_framework/System.Diagnostics.TextWriterTraceListener.cdnt50v9os.wasm", __spawnjsBundleUrl).href;

	var System_Diagnostics_Tools_t3m1l39e6p_wasm = new URL("_framework/System.Diagnostics.Tools.t3m1l39e6p.wasm", __spawnjsBundleUrl).href;

	var System_Diagnostics_TraceSource_zrv18lfl38_wasm = new URL("_framework/System.Diagnostics.TraceSource.zrv18lfl38.wasm", __spawnjsBundleUrl).href;

	var System_Diagnostics_Tracing_zzhdvwot6d_wasm = new URL("_framework/System.Diagnostics.Tracing.zzhdvwot6d.wasm", __spawnjsBundleUrl).href;

	var System_Drawing_Primitives_tbull4omkp_wasm = new URL("_framework/System.Drawing.Primitives.tbull4omkp.wasm", __spawnjsBundleUrl).href;

	var System_Drawing_pwdlro8g7h_wasm = new URL("_framework/System.Drawing.pwdlro8g7h.wasm", __spawnjsBundleUrl).href;

	var System_Dynamic_Runtime_4ntfh56y3z_wasm = new URL("_framework/System.Dynamic.Runtime.4ntfh56y3z.wasm", __spawnjsBundleUrl).href;

	var System_Formats_Asn1_gl06028xme_wasm = new URL("_framework/System.Formats.Asn1.gl06028xme.wasm", __spawnjsBundleUrl).href;

	var System_Formats_Tar_augpvsg902_wasm = new URL("_framework/System.Formats.Tar.augpvsg902.wasm", __spawnjsBundleUrl).href;

	var System_Globalization_Calendars_59zw885ogu_wasm = new URL("_framework/System.Globalization.Calendars.59zw885ogu.wasm", __spawnjsBundleUrl).href;

	var System_Globalization_Extensions_6nmvvbd3r5_wasm = new URL("_framework/System.Globalization.Extensions.6nmvvbd3r5.wasm", __spawnjsBundleUrl).href;

	var System_Globalization_st6asri8gu_wasm = new URL("_framework/System.Globalization.st6asri8gu.wasm", __spawnjsBundleUrl).href;

	var System_IO_Compression_Brotli_16ej7nkjei_wasm = new URL("_framework/System.IO.Compression.Brotli.16ej7nkjei.wasm", __spawnjsBundleUrl).href;

	var System_IO_Compression_FileSystem_y6naxhapip_wasm = new URL("_framework/System.IO.Compression.FileSystem.y6naxhapip.wasm", __spawnjsBundleUrl).href;

	var System_IO_Compression_ZipFile_u7y0hfdv3u_wasm = new URL("_framework/System.IO.Compression.ZipFile.u7y0hfdv3u.wasm", __spawnjsBundleUrl).href;

	var System_IO_Compression_s15cnne27f_wasm = new URL("_framework/System.IO.Compression.s15cnne27f.wasm", __spawnjsBundleUrl).href;

	var System_IO_FileSystem_AccessControl_nds4w91mjx_wasm = new URL("_framework/System.IO.FileSystem.AccessControl.nds4w91mjx.wasm", __spawnjsBundleUrl).href;

	var System_IO_FileSystem_DriveInfo_u5l4u1hfje_wasm = new URL("_framework/System.IO.FileSystem.DriveInfo.u5l4u1hfje.wasm", __spawnjsBundleUrl).href;

	var System_IO_FileSystem_Primitives_0raac75vf2_wasm = new URL("_framework/System.IO.FileSystem.Primitives.0raac75vf2.wasm", __spawnjsBundleUrl).href;

	var System_IO_FileSystem_Watcher_r9o2reivhr_wasm = new URL("_framework/System.IO.FileSystem.Watcher.r9o2reivhr.wasm", __spawnjsBundleUrl).href;

	var System_IO_FileSystem_hjfsh05g0h_wasm = new URL("_framework/System.IO.FileSystem.hjfsh05g0h.wasm", __spawnjsBundleUrl).href;

	var System_IO_IsolatedStorage_8jil3noepi_wasm = new URL("_framework/System.IO.IsolatedStorage.8jil3noepi.wasm", __spawnjsBundleUrl).href;

	var System_IO_MemoryMappedFiles_bdbv8tkkuz_wasm = new URL("_framework/System.IO.MemoryMappedFiles.bdbv8tkkuz.wasm", __spawnjsBundleUrl).href;

	var System_IO_Pipelines_2j5qlcz86b_wasm = new URL("_framework/System.IO.Pipelines.2j5qlcz86b.wasm", __spawnjsBundleUrl).href;

	var System_IO_Pipes_AccessControl_0b9gr52f6r_wasm = new URL("_framework/System.IO.Pipes.AccessControl.0b9gr52f6r.wasm", __spawnjsBundleUrl).href;

	var System_IO_Pipes_tach20unsy_wasm = new URL("_framework/System.IO.Pipes.tach20unsy.wasm", __spawnjsBundleUrl).href;

	var System_IO_UnmanagedMemoryStream_4293nnpy9p_wasm = new URL("_framework/System.IO.UnmanagedMemoryStream.4293nnpy9p.wasm", __spawnjsBundleUrl).href;

	var System_IO_chzh0cy84l_wasm = new URL("_framework/System.IO.chzh0cy84l.wasm", __spawnjsBundleUrl).href;

	var System_Linq_AsyncEnumerable_fe8bng7bbj_wasm = new URL("_framework/System.Linq.AsyncEnumerable.fe8bng7bbj.wasm", __spawnjsBundleUrl).href;

	var System_Linq_Expressions_8yaw7ubz2w_wasm = new URL("_framework/System.Linq.Expressions.8yaw7ubz2w.wasm", __spawnjsBundleUrl).href;

	var System_Linq_Parallel_470a8af0ph_wasm = new URL("_framework/System.Linq.Parallel.470a8af0ph.wasm", __spawnjsBundleUrl).href;

	var System_Linq_Queryable_o1xtl5yoai_wasm = new URL("_framework/System.Linq.Queryable.o1xtl5yoai.wasm", __spawnjsBundleUrl).href;

	var System_Linq_pk5ssrjgou_wasm = new URL("_framework/System.Linq.pk5ssrjgou.wasm", __spawnjsBundleUrl).href;

	var System_Memory_5j1qoiremd_wasm = new URL("_framework/System.Memory.5j1qoiremd.wasm", __spawnjsBundleUrl).href;

	var System_Net_Http_Json_gtc0qqhhvd_wasm = new URL("_framework/System.Net.Http.Json.gtc0qqhhvd.wasm", __spawnjsBundleUrl).href;

	var System_Net_Http_fuxbkyqleh_wasm = new URL("_framework/System.Net.Http.fuxbkyqleh.wasm", __spawnjsBundleUrl).href;

	var System_Net_HttpListener_k6ougt0aot_wasm = new URL("_framework/System.Net.HttpListener.k6ougt0aot.wasm", __spawnjsBundleUrl).href;

	var System_Net_Mail_j76t59upuj_wasm = new URL("_framework/System.Net.Mail.j76t59upuj.wasm", __spawnjsBundleUrl).href;

	var System_Net_NameResolution_y1tpv4fogl_wasm = new URL("_framework/System.Net.NameResolution.y1tpv4fogl.wasm", __spawnjsBundleUrl).href;

	var System_Net_NetworkInformation_nkra6rbbyy_wasm = new URL("_framework/System.Net.NetworkInformation.nkra6rbbyy.wasm", __spawnjsBundleUrl).href;

	var System_Net_Ping_5cgji5jtu4_wasm = new URL("_framework/System.Net.Ping.5cgji5jtu4.wasm", __spawnjsBundleUrl).href;

	var System_Net_Primitives_v6meumvg4b_wasm = new URL("_framework/System.Net.Primitives.v6meumvg4b.wasm", __spawnjsBundleUrl).href;

	var System_Net_Quic_skhr06c4cd_wasm = new URL("_framework/System.Net.Quic.skhr06c4cd.wasm", __spawnjsBundleUrl).href;

	var System_Net_Requests_5ixeckqjzn_wasm = new URL("_framework/System.Net.Requests.5ixeckqjzn.wasm", __spawnjsBundleUrl).href;

	var System_Net_Security_dog7ljfpbn_wasm = new URL("_framework/System.Net.Security.dog7ljfpbn.wasm", __spawnjsBundleUrl).href;

	var System_Net_ServerSentEvents_qk3alqci3v_wasm = new URL("_framework/System.Net.ServerSentEvents.qk3alqci3v.wasm", __spawnjsBundleUrl).href;

	var System_Net_ServicePoint_8fwhqqkray_wasm = new URL("_framework/System.Net.ServicePoint.8fwhqqkray.wasm", __spawnjsBundleUrl).href;

	var System_Net_Sockets_5hbu4pce50_wasm = new URL("_framework/System.Net.Sockets.5hbu4pce50.wasm", __spawnjsBundleUrl).href;

	var System_Net_WebClient_9yrlmkwyxo_wasm = new URL("_framework/System.Net.WebClient.9yrlmkwyxo.wasm", __spawnjsBundleUrl).href;

	var System_Net_WebHeaderCollection_ytmf2sna1i_wasm = new URL("_framework/System.Net.WebHeaderCollection.ytmf2sna1i.wasm", __spawnjsBundleUrl).href;

	var System_Net_WebProxy_iatxvjaryx_wasm = new URL("_framework/System.Net.WebProxy.iatxvjaryx.wasm", __spawnjsBundleUrl).href;

	var System_Net_WebSockets_Client_qrsr94qo0i_wasm = new URL("_framework/System.Net.WebSockets.Client.qrsr94qo0i.wasm", __spawnjsBundleUrl).href;

	var System_Net_WebSockets_jwb0l3lqdo_wasm = new URL("_framework/System.Net.WebSockets.jwb0l3lqdo.wasm", __spawnjsBundleUrl).href;

	var System_Net_mvvivxrphp_wasm = new URL("_framework/System.Net.mvvivxrphp.wasm", __spawnjsBundleUrl).href;

	var System_Numerics_Vectors_rsl0xynrn8_wasm = new URL("_framework/System.Numerics.Vectors.rsl0xynrn8.wasm", __spawnjsBundleUrl).href;

	var System_Numerics_k59e2wpgnt_wasm = new URL("_framework/System.Numerics.k59e2wpgnt.wasm", __spawnjsBundleUrl).href;

	var System_ObjectModel_2m3o7wywsh_wasm = new URL("_framework/System.ObjectModel.2m3o7wywsh.wasm", __spawnjsBundleUrl).href;

	var System_Private_DataContractSerialization_ib0fzsrg4f_wasm = new URL("_framework/System.Private.DataContractSerialization.ib0fzsrg4f.wasm", __spawnjsBundleUrl).href;

	var System_Private_Uri_216i2r3ke2_wasm = new URL("_framework/System.Private.Uri.216i2r3ke2.wasm", __spawnjsBundleUrl).href;

	var System_Private_Xml_Linq_55k70lcpv3_wasm = new URL("_framework/System.Private.Xml.Linq.55k70lcpv3.wasm", __spawnjsBundleUrl).href;

	var System_Private_Xml_jzjau7uy88_wasm = new URL("_framework/System.Private.Xml.jzjau7uy88.wasm", __spawnjsBundleUrl).href;

	var System_Reflection_DispatchProxy_9pthrofoi2_wasm = new URL("_framework/System.Reflection.DispatchProxy.9pthrofoi2.wasm", __spawnjsBundleUrl).href;

	var System_Reflection_Emit_ILGeneration_nfq0xqtuv1_wasm = new URL("_framework/System.Reflection.Emit.ILGeneration.nfq0xqtuv1.wasm", __spawnjsBundleUrl).href;

	var System_Reflection_Emit_Lightweight_bw3apkjkbz_wasm = new URL("_framework/System.Reflection.Emit.Lightweight.bw3apkjkbz.wasm", __spawnjsBundleUrl).href;

	var System_Reflection_Emit_ns9d8fja45_wasm = new URL("_framework/System.Reflection.Emit.ns9d8fja45.wasm", __spawnjsBundleUrl).href;

	var System_Reflection_Extensions_06kswe16l2_wasm = new URL("_framework/System.Reflection.Extensions.06kswe16l2.wasm", __spawnjsBundleUrl).href;

	var System_Reflection_Metadata_ncci03uavv_wasm = new URL("_framework/System.Reflection.Metadata.ncci03uavv.wasm", __spawnjsBundleUrl).href;

	var System_Reflection_Primitives_4qshqi8nx8_wasm = new URL("_framework/System.Reflection.Primitives.4qshqi8nx8.wasm", __spawnjsBundleUrl).href;

	var System_Reflection_TypeExtensions_bgejrblcpq_wasm = new URL("_framework/System.Reflection.TypeExtensions.bgejrblcpq.wasm", __spawnjsBundleUrl).href;

	var System_Reflection_q5pph6ivt1_wasm = new URL("_framework/System.Reflection.q5pph6ivt1.wasm", __spawnjsBundleUrl).href;

	var System_Resources_Reader_9h4ramafl0_wasm = new URL("_framework/System.Resources.Reader.9h4ramafl0.wasm", __spawnjsBundleUrl).href;

	var System_Resources_ResourceManager_zrir5h1umk_wasm = new URL("_framework/System.Resources.ResourceManager.zrir5h1umk.wasm", __spawnjsBundleUrl).href;

	var System_Resources_Writer_akihx3f4iu_wasm = new URL("_framework/System.Resources.Writer.akihx3f4iu.wasm", __spawnjsBundleUrl).href;

	var System_Runtime_CompilerServices_Unsafe_jdv4r4rlct_wasm = new URL("_framework/System.Runtime.CompilerServices.Unsafe.jdv4r4rlct.wasm", __spawnjsBundleUrl).href;

	var System_Runtime_CompilerServices_VisualC_do64y64gw2_wasm = new URL("_framework/System.Runtime.CompilerServices.VisualC.do64y64gw2.wasm", __spawnjsBundleUrl).href;

	var System_Runtime_Extensions_pzcfr28hvm_wasm = new URL("_framework/System.Runtime.Extensions.pzcfr28hvm.wasm", __spawnjsBundleUrl).href;

	var System_Runtime_Handles_ezzw1a2mjx_wasm = new URL("_framework/System.Runtime.Handles.ezzw1a2mjx.wasm", __spawnjsBundleUrl).href;

	var System_Runtime_InteropServices_RuntimeInformation_9aq4cmflh6_wasm = new URL("_framework/System.Runtime.InteropServices.RuntimeInformation.9aq4cmflh6.wasm", __spawnjsBundleUrl).href;

	var System_Runtime_InteropServices_fjh44i42r8_wasm = new URL("_framework/System.Runtime.InteropServices.fjh44i42r8.wasm", __spawnjsBundleUrl).href;

	var System_Runtime_Intrinsics_wgyu1wp5m9_wasm = new URL("_framework/System.Runtime.Intrinsics.wgyu1wp5m9.wasm", __spawnjsBundleUrl).href;

	var System_Runtime_Loader_a3qwhbpxwd_wasm = new URL("_framework/System.Runtime.Loader.a3qwhbpxwd.wasm", __spawnjsBundleUrl).href;

	var System_Runtime_Numerics_x8cxdo5l5k_wasm = new URL("_framework/System.Runtime.Numerics.x8cxdo5l5k.wasm", __spawnjsBundleUrl).href;

	var System_Runtime_Serialization_2acnwkgkfe_wasm = new URL("_framework/System.Runtime.Serialization.2acnwkgkfe.wasm", __spawnjsBundleUrl).href;

	var System_Runtime_Serialization_Formatters_z05d0r794d_wasm = new URL("_framework/System.Runtime.Serialization.Formatters.z05d0r794d.wasm", __spawnjsBundleUrl).href;

	var System_Runtime_Serialization_Json_d66rmb0eo4_wasm = new URL("_framework/System.Runtime.Serialization.Json.d66rmb0eo4.wasm", __spawnjsBundleUrl).href;

	var System_Runtime_Serialization_Primitives_glvnlxc1k6_wasm = new URL("_framework/System.Runtime.Serialization.Primitives.glvnlxc1k6.wasm", __spawnjsBundleUrl).href;

	var System_Runtime_Serialization_Xml_ytza9l0qpl_wasm = new URL("_framework/System.Runtime.Serialization.Xml.ytza9l0qpl.wasm", __spawnjsBundleUrl).href;

	var System_Runtime_powqjx2y2q_wasm = new URL("_framework/System.Runtime.powqjx2y2q.wasm", __spawnjsBundleUrl).href;

	var System_Security_31ltijon83_wasm = new URL("_framework/System.Security.31ltijon83.wasm", __spawnjsBundleUrl).href;

	var System_Security_AccessControl_dtrxwl1f9q_wasm = new URL("_framework/System.Security.AccessControl.dtrxwl1f9q.wasm", __spawnjsBundleUrl).href;

	var System_Security_Claims_e9zc8spble_wasm = new URL("_framework/System.Security.Claims.e9zc8spble.wasm", __spawnjsBundleUrl).href;

	var System_Security_Cryptography_5r11nnairr_wasm = new URL("_framework/System.Security.Cryptography.5r11nnairr.wasm", __spawnjsBundleUrl).href;

	var System_Security_Cryptography_Algorithms_42run2w17y_wasm = new URL("_framework/System.Security.Cryptography.Algorithms.42run2w17y.wasm", __spawnjsBundleUrl).href;

	var System_Security_Cryptography_Cng_ecsi5ct4qt_wasm = new URL("_framework/System.Security.Cryptography.Cng.ecsi5ct4qt.wasm", __spawnjsBundleUrl).href;

	var System_Security_Cryptography_Csp_45z77yg6vq_wasm = new URL("_framework/System.Security.Cryptography.Csp.45z77yg6vq.wasm", __spawnjsBundleUrl).href;

	var System_Security_Cryptography_Encoding_ypvf3damwz_wasm = new URL("_framework/System.Security.Cryptography.Encoding.ypvf3damwz.wasm", __spawnjsBundleUrl).href;

	var System_Security_Cryptography_OpenSsl_10sodzdw3q_wasm = new URL("_framework/System.Security.Cryptography.OpenSsl.10sodzdw3q.wasm", __spawnjsBundleUrl).href;

	var System_Security_Cryptography_Primitives_zwxo4rn99p_wasm = new URL("_framework/System.Security.Cryptography.Primitives.zwxo4rn99p.wasm", __spawnjsBundleUrl).href;

	var System_Security_Cryptography_X509Certificates_vozkxy3mwc_wasm = new URL("_framework/System.Security.Cryptography.X509Certificates.vozkxy3mwc.wasm", __spawnjsBundleUrl).href;

	var System_Security_Principal_Windows_gg45zbk2kn_wasm = new URL("_framework/System.Security.Principal.Windows.gg45zbk2kn.wasm", __spawnjsBundleUrl).href;

	var System_Security_Principal_wk6v31tl9e_wasm = new URL("_framework/System.Security.Principal.wk6v31tl9e.wasm", __spawnjsBundleUrl).href;

	var System_Security_SecureString_wjszk1rste_wasm = new URL("_framework/System.Security.SecureString.wjszk1rste.wasm", __spawnjsBundleUrl).href;

	var System_ServiceModel_Web_w14gbmywyl_wasm = new URL("_framework/System.ServiceModel.Web.w14gbmywyl.wasm", __spawnjsBundleUrl).href;

	var System_ServiceProcess_l4f61209bp_wasm = new URL("_framework/System.ServiceProcess.l4f61209bp.wasm", __spawnjsBundleUrl).href;

	var System_Text_Encoding_CodePages_5mg8jbfuy5_wasm = new URL("_framework/System.Text.Encoding.CodePages.5mg8jbfuy5.wasm", __spawnjsBundleUrl).href;

	var System_Text_Encoding_Extensions_t2crbj1ybi_wasm = new URL("_framework/System.Text.Encoding.Extensions.t2crbj1ybi.wasm", __spawnjsBundleUrl).href;

	var System_Text_Encoding_qaykt4r6hz_wasm = new URL("_framework/System.Text.Encoding.qaykt4r6hz.wasm", __spawnjsBundleUrl).href;

	var System_Text_Encodings_Web_1h5r59d15v_wasm = new URL("_framework/System.Text.Encodings.Web.1h5r59d15v.wasm", __spawnjsBundleUrl).href;

	var System_Text_Json_e673apfr69_wasm = new URL("_framework/System.Text.Json.e673apfr69.wasm", __spawnjsBundleUrl).href;

	var System_Text_RegularExpressions_fyrkmgdb3l_wasm = new URL("_framework/System.Text.RegularExpressions.fyrkmgdb3l.wasm", __spawnjsBundleUrl).href;

	var System_Threading_7344zfff66_wasm = new URL("_framework/System.Threading.7344zfff66.wasm", __spawnjsBundleUrl).href;

	var System_Threading_AccessControl_7p4y18tjc3_wasm = new URL("_framework/System.Threading.AccessControl.7p4y18tjc3.wasm", __spawnjsBundleUrl).href;

	var System_Threading_Channels_f223rwq2jb_wasm = new URL("_framework/System.Threading.Channels.f223rwq2jb.wasm", __spawnjsBundleUrl).href;

	var System_Threading_Overlapped_bpecdx2e66_wasm = new URL("_framework/System.Threading.Overlapped.bpecdx2e66.wasm", __spawnjsBundleUrl).href;

	var System_Threading_Tasks_Dataflow_gszp8swcij_wasm = new URL("_framework/System.Threading.Tasks.Dataflow.gszp8swcij.wasm", __spawnjsBundleUrl).href;

	var System_Threading_Tasks_Extensions_6bjdsuafmh_wasm = new URL("_framework/System.Threading.Tasks.Extensions.6bjdsuafmh.wasm", __spawnjsBundleUrl).href;

	var System_Threading_Tasks_Parallel_vzf81ufza7_wasm = new URL("_framework/System.Threading.Tasks.Parallel.vzf81ufza7.wasm", __spawnjsBundleUrl).href;

	var System_Threading_Tasks_zmafx12asy_wasm = new URL("_framework/System.Threading.Tasks.zmafx12asy.wasm", __spawnjsBundleUrl).href;

	var System_Threading_Thread_6ysrquyrem_wasm = new URL("_framework/System.Threading.Thread.6ysrquyrem.wasm", __spawnjsBundleUrl).href;

	var System_Threading_ThreadPool_aznafrlh8f_wasm = new URL("_framework/System.Threading.ThreadPool.aznafrlh8f.wasm", __spawnjsBundleUrl).href;

	var System_Threading_Timer_ovontyky2w_wasm = new URL("_framework/System.Threading.Timer.ovontyky2w.wasm", __spawnjsBundleUrl).href;

	var System_Transactions_04cpi1qgv8_wasm = new URL("_framework/System.Transactions.04cpi1qgv8.wasm", __spawnjsBundleUrl).href;

	var System_Transactions_Local_55lgn73eaq_wasm = new URL("_framework/System.Transactions.Local.55lgn73eaq.wasm", __spawnjsBundleUrl).href;

	var System_ValueTuple_r6rjv7zgai_wasm = new URL("_framework/System.ValueTuple.r6rjv7zgai.wasm", __spawnjsBundleUrl).href;

	var System_Web_5kg5j03v4e_wasm = new URL("_framework/System.Web.5kg5j03v4e.wasm", __spawnjsBundleUrl).href;

	var System_Web_HttpUtility_wfh2q2m40u_wasm = new URL("_framework/System.Web.HttpUtility.wfh2q2m40u.wasm", __spawnjsBundleUrl).href;

	var System_Windows_t9srr0oh8z_wasm = new URL("_framework/System.Windows.t9srr0oh8z.wasm", __spawnjsBundleUrl).href;

	var System_Xml_Linq_c37rw32ke2_wasm = new URL("_framework/System.Xml.Linq.c37rw32ke2.wasm", __spawnjsBundleUrl).href;

	var System_Xml_ReaderWriter_hjipr6o8e8_wasm = new URL("_framework/System.Xml.ReaderWriter.hjipr6o8e8.wasm", __spawnjsBundleUrl).href;

	var System_Xml_Serialization_vgaojic1y3_wasm = new URL("_framework/System.Xml.Serialization.vgaojic1y3.wasm", __spawnjsBundleUrl).href;

	var System_Xml_XDocument_0znl6eliw6_wasm = new URL("_framework/System.Xml.XDocument.0znl6eliw6.wasm", __spawnjsBundleUrl).href;

	var System_Xml_XPath_0fiux3wlxc_wasm = new URL("_framework/System.Xml.XPath.0fiux3wlxc.wasm", __spawnjsBundleUrl).href;

	var System_Xml_XPath_XDocument_34yievlbh5_wasm = new URL("_framework/System.Xml.XPath.XDocument.34yievlbh5.wasm", __spawnjsBundleUrl).href;

	var System_Xml_XmlDocument_a7ih9y1927_wasm = new URL("_framework/System.Xml.XmlDocument.a7ih9y1927.wasm", __spawnjsBundleUrl).href;

	var System_Xml_XmlSerializer_zw1d5ck66d_wasm = new URL("_framework/System.Xml.XmlSerializer.zw1d5ck66d.wasm", __spawnjsBundleUrl).href;

	var System_Xml_n9yqof0ae0_wasm = new URL("_framework/System.Xml.n9yqof0ae0.wasm", __spawnjsBundleUrl).href;

	var WindowsBase_dc3atr2he1_wasm = new URL("_framework/WindowsBase.dc3atr2he1.wasm", __spawnjsBundleUrl).href;

	var mscorlib_ufp82kajh9_wasm = new URL("_framework/mscorlib.ufp82kajh9.wasm", __spawnjsBundleUrl).href;

	var netstandard_1j8cebucov_wasm = new URL("_framework/netstandard.1j8cebucov.wasm", __spawnjsBundleUrl).href;

	var websocket_sharp_hxolgqcoj5_wasm = new URL("_framework/websocket-sharp.hxolgqcoj5.wasm", __spawnjsBundleUrl).href;

	var SpawnDev_SpawnJS_kamlhbo8li_lib_module$1 = {};

	var hasRequiredSpawnDev_SpawnJS_kamlhbo8li_lib_module;

	function requireSpawnDev_SpawnJS_kamlhbo8li_lib_module () {
		if (hasRequiredSpawnDev_SpawnJS_kamlhbo8li_lib_module) return SpawnDev_SpawnJS_kamlhbo8li_lib_module$1;
		hasRequiredSpawnDev_SpawnJS_kamlhbo8li_lib_module = 1;

		// SpawnJSInterop - the Javascript half of SpawnJS.
		//
		// Architecture: every JS value that .Net needs to reference is kept in an id-keyed table
		// (spawnJSObjects) and addressed from .Net by that numeric id. .Net never receives a live JS object
		// handle (no Microsoft JSObject), only ids and primitives - which is what lets the .Net side avoid
		// JSObject and its disposal quirk entirely. .Net "holds" a value (spawnJSObjectHold -> id) and later
		// "releases" it (spawnJSObjectRelease) so it can be garbage-collected.
		//
		// Negative ids are reserved sentinels resolved without a table lookup:
		//   -1 globalThis, -2 undefined, -3 null, -4 the spawnJSObjects table, SpawnJSInterop.
		//
		// Calls flow through _spawnJSInteropCall (sync) / _spawnJSInteropCallAsync (async). The whole call - which static
		// method here, the returnType code (see ReturnType.cs), every argument - is written by .Net onto its call tape
		// (JSTape.cs) in .Net memory and crosses ONCE: the call reads it straight off the WASM heap and writes the result
		// back over the same frame. Each call carries its dotnetId and frame address, so nothing here is shared between
		// .Net instances beyond this class.
		(function () {
		    if (globalThis.SpawnJSInterop) return;
		    class SpawnJSInterop {
		        // enables verbose logging
		        static verbose = globalThis.spawnJSInteropVerbose;
		        // ArrayBufferView constructors
		        static HeapViewCtors = [
		            globalThis.BigInt64Array,                     // 0: BigInt64Array
		            globalThis.BigUint64Array,                    // 1: BigUInt64Array
		            globalThis.Float16Array,                      // 2: Float16Array
		            globalThis.Float32Array,                      // 3: Float32Array
		            globalThis.Float64Array,                      // 4: Float64Array
		            globalThis.Int16Array,                        // 5: Int16Array
		            globalThis.Int32Array,                        // 6: Int32Array
		            globalThis.Int8Array,                         // 7: Int8Array
		            globalThis.Uint16Array,                       // 8: Uint16Array
		            globalThis.Uint32Array,                       // 9: Uint32Array
		            globalThis.Uint8Array,                        // 10: Uint8Array
		            globalThis.Uint8ClampedArray,                 // 11: Uint8ClampedArray
		            globalThis.DataView                           // 12: DataView
		        ];
		        static _revivers = [];
		        static _replacers = [];
		        // method names for index based calling as an alternative to string
		        static _methodMapNames = [];
		        // methods mapped by index for index based calling as an alternative to string
		        static _methodMap = [];
		        // The id -> JS value table. Holds every value .Net currently references.
		        static spawnJSObjects = {};
		        // Monotonic id source; never reused, so a stale .Net id can never collide with a live value.
		        static _sjsObjectIdNext = 0;
		        // .Net Wasm app instance infos
		        static _instances = {};
		        // .Net callbacks
		        static _callbacks = {};
		        static _detachedSentinelId = null;
		        // static constructor
		        static {
		            // SpawnJSInterop.registerReviver('__reviverTest', (key, value) => {
		            //     if (SpawnJSInterop.verbose) console.log('[SpawnJSInterop] reviver test', key, value);
		            //     return value;
		            // });
		            // SpawnJSInterop.registerReplacer('__replacerTest', (key, value) => {
		            //     if (SpawnJSInterop.verbose) console.log('[SpawnJSInterop] replacer test', key, value);
		            //     return value;
		            // });
		            SpawnJSInterop.refreshMethodMap();
		            // detachedHeap sentinel
		            this._detachedSentinelId = setInterval(() => SpawnJSInterop.detachedEventCheck(), 500);
		        }

		        // JSImports
		        // Methods accessed via JSImport only send and recieve basic
		        // data types and are used to support the marshalling framework
		        // that allows working with much more advanced data types.

		        // JSImport
		        // double _registerInstance(
		        //   JSObject dotnetInstance,
		        //   [JSMarshalAs<JSType.Function>] Action onMethodAdded,
		        //   [JSMarshalAs<JSType.Function<JSType.Number, JSType.String>>] Action<double, string> onAsyncResolvedVoid,
		        //   [JSMarshalAs<JSType.Function<JSType.Number, JSType.Number, JSType.String>>] Action<double, double, string> onAsyncResolvedDouble,
		        //   [JSMarshalAs<JSType.Function<JSType.Number, JSType.Boolean, JSType.String>>] Action<double, bool, string> onAsyncResolvedBool,
		        //   [JSMarshalAs<JSType.Function<JSType.Number, JSType.String, JSType.String>>] Action<double, string, string> onAsyncResolvedString,
		        //   [JSMarshalAs<JSType.Function<JSType.Number, JSType.Any, JSType.String>>] Action<double, object, string> onAsyncResolvedDoubleNullable,
		        //   [JSMarshalAs<JSType.Function<JSType.Number, JSType.Any, JSType.String>>] Action<double, object, string> onAsyncResolvedBooleanNullable,
		        //   [JSMarshalAs<JSType.Function<JSType.Number, JSType.Number, JSType.String>>] Action<double, int, string> onAsyncResolvedInt32,
		        //   [JSMarshalAs<JSType.Function<JSType.Number, JSType.Any, JSType.String>>] Action<double, object, string> onAsyncResolvedInt32Nullable,
		        //   [JSMarshalAs<JSType.Function<JSType.Number, JSType.Number>>] Action<long, long> onDetachedHeap,
		        //   [JSMarshalAs<JSType.Function<JSType.Number, JSType.Number, JSType.Number>>] Action<double, double, double> onCallback,
		        //   [JSMarshalAs<JSType.Function<JSType.Number, JSType.Number, JSType.String>>] Action<double, int, string> onAsyncResolvedTape)
		        static _registerInstance(
		            dotnet,
		            onMethodAdded,
		            resolveVoid,
		            resolveDouble,
		            resolveBoolean,
		            resolveString,
		            resolveDoubleNullable,
		            resolveBooleanNullable,
		            resolveInt32,
		            resolveInt32Nullable,
		            onDetachedHeap,
		            handleCallback,
		            resolveTape
		            ) {
		            if (!dotnet) throw new Error('dotnet not set');
		            var instanceInfo = SpawnJSInterop._getInstaceFromDotNet(dotnet);
		            if (instanceInfo) return instanceInfo.dotnetId;

		            var dotnetId = SpawnJSInterop.spawnJSObjectHold(dotnet);

		            // attach the heap buffer to instanceInfo so it can be monitored for detach events
		            var heapBuffer = SpawnJSInterop.wasmMemoryBuffer(dotnet);

		            var instanceInfo = { heapBuffer, dotnet, dotnetId, onMethodAdded, resolveVoid, resolveDouble, resolveBoolean, resolveString, resolveDoubleNullable, resolveBooleanNullable, resolveInt32, resolveInt32Nullable, handleCallback, onDetachedHeap, resolveTape };
		            SpawnJSInterop._instances[dotnetId] = instanceInfo;

		            instanceInfo.heapBufferSize = heapBuffer.byteLength;
		            instanceInfo.getHeap = () => {
		                if (instanceInfo.heapBuffer.detached) {
		                    if (SpawnJSInterop.verbose) console.log(`Detached heap detected for: ${dotnetId}`);
		                    // get the new heap buffer
		                    instanceInfo.heapBuffer = SpawnJSInterop.wasmMemoryBuffer(dotnet);
		                    const oldSize = instanceInfo.heapBufferSize;
		                    instanceInfo.heapBufferSize = instanceInfo.heapBuffer.byteLength;
		                    // notify the instance
		                    instanceInfo.onDetachedHeap(oldSize, instanceInfo.heapBuffer.byteLength);
		                }
		                return instanceInfo.heapBuffer;
		            };

		            if (SpawnJSInterop.verbose) console.log('[SpawnJSInterop] Instance registered', instanceInfo);
		            return dotnetId;
		        }
		        // Call tape value tags - JSTape.Tag* in JSTape.cs must match
		        static TapeTag = { Undefined: 0, Null: 1, Number: 2, Boolean: 3, String: 4, Ref: 5, Callback: 6, Absent: 8, Object: 9, Shape: 10, Array: 11, Numbers: 12, HeapView: 13, Record: 14, Revive: 15 };
		        // TagNumbers kinds - JSTape.NumberKind must match
		        static TapeNumberCtors = [Int8Array, Uint8Array, Int16Array, Uint16Array, Int32Array, Uint32Array, Float32Array, Float64Array];
		        // what a member written as TagAbsent reads as: the property is not assigned
		        static _tapeAbsent = Object.freeze({});

		        // Main .Net to JS entrypoint (synchronous)
		        // The frame at address holds the whole call (see JSTape.cs). The result is written back over the frame and
		        // the return value is its byte length - or minus the bytes it needs when it does not fit in capacity, in
		        // which case it is kept on the instance for _spawnJSInteropCallResult.
		        // JSImport
		        // int _spawnJSInteropCall(double dotnetId, double address, int length, int capacity);
		        static _spawnJSInteropCall(dotnetId, address, length, capacity) {
		            // no detachedEventCheck(): _tapeViews checks this instance's heap, and walking every OTHER instance on
		            // every call was redundant - each is checked on its own calls and by the 500 ms timer
		            try {
		                var instance = SpawnJSInterop.getInstace(dotnetId);
		                var call = SpawnJSInterop._tapeReadCall(instance, address, length, dotnetId);
		                var ret = call.target(...call.args);
		                ret = SpawnJSInterop.replaceValue(null, ret, false);
		                return SpawnJSInterop._tapeWriteResult(instance, call.returnType, ret, address, capacity);
		            } catch (ex) {
		                throw SpawnJSInterop._thrown(ex);
		            }
		        }
		        // What a synchronous call throws goes to .Net as it is. .Net makes its own JSException of it, which has the error's text but
		        // not its name. SpawnJSRuntime fetches name and message with _takeError and throws SpawnJS's JSException, as for an awaited call.
		        static _lastError = null;
		        static _thrown(ex) {
		            SpawnJSInterop._lastError = SpawnJSInterop.errorToString(ex);
		            return ex ?? new Error('Unknown error');    // .Net takes a thrown null or undefined for no error at all
		        }
		        // JSImport
		        // string? _takeError();
		        static _takeError() {
		            var error = SpawnJSInterop._lastError;
		            SpawnJSInterop._lastError = null;
		            return error;
		        }
		        // The result that did not fit behind its frame
		        // JSImport
		        // int _spawnJSInteropCallResult(double dotnetId, double address, int capacity);
		        static _spawnJSInteropCallResult(dotnetId, address, capacity) {
		            var instance = SpawnJSInterop.getInstace(dotnetId);
		            var bytes = instance.tapePendingResult;
		            instance.tapePendingResult = undefined;
		            if (!bytes) throw new Error('SpawnJSInterop: no tape result is being held');
		            if (bytes.byteLength > capacity) throw new Error(`SpawnJSInterop: a held tape result of ${bytes.byteLength} bytes does not fit in ${capacity}`);
		            var views = SpawnJSInterop._tapeViews(instance, address + bytes.byteLength);
		            new Uint8Array(views.buffer, address, bytes.byteLength).set(bytes);
		            return bytes.byteLength;
		        }
		        // Main .Net to JS entrypoint (asynchronous)
		        // Reads the frame and starts the call before returning, because .Net releases the frame as soon as this returns.
		        // Returns 1 when the frame was read and the call started, 0 when it could not be read - that failure has already
		        // gone to the resolver, so the awaiting Task fails rather than hanging.
		        // JSImport
		        // int _spawnJSInteropCallAsync(double dotnetId, double asyncCallId, double address, int length);
		        static _spawnJSInteropCallAsync(dotnetId, asyncCallId, address, length) {
		            var instance = SpawnJSInterop.getInstace(dotnetId);
		            var returnType = SpawnJSInterop._tapeViews(instance, address + length).f64[(address >>> 3) + 1];
		            var call;
		            try {
		                call = SpawnJSInterop._tapeReadCall(instance, address, length, dotnetId);
		            } catch (ex) {
		                SpawnJSInterop._resolveAsync(instance, returnType, asyncCallId, null, SpawnJSInterop.errorToString(ex));
		                return 0;
		            }
		            SpawnJSInterop._runAsync(instance, returnType, asyncCallId, call);
		            return 1;
		        }
		        static async _runAsync(instance, returnType, asyncCallId, call) {
		            var error = null;
		            var ret = null;
		            var heldBytes = -1;
		            try {
		                ret = call.target(...call.args);
		                ret = await ret;
		                ret = SpawnJSInterop.replaceValue(null, ret, false);
		                if (returnType > 10) {
		                    // a composite schema: encoded here and held; .Net fetches it with _spawnJSInteropCallResult
		                    heldBytes = SpawnJSInterop._tapeHoldResult(instance, SpawnJSInterop._tapeSchema(instance, returnType), ret);
		                } else {
		                    // prepare using returnType
		                    ret = SpawnJSInterop._serializeToNet(returnType, ret);
		                }
		            } catch (ex) {
		                error = SpawnJSInterop.errorToString(ex);
		                ret = null;
		            }
		            if (heldBytes >= 0) instance.resolveTape(asyncCallId, heldBytes, null);
		            else SpawnJSInterop._resolveAsync(instance, returnType, asyncCallId, ret, error);
		        }
		        static _resolveAsync(instance, returnType, asyncCallId, ret, error) {
		            if (returnType > 10) {
		                // a composite schema that failed: nothing is held
		                instance.resolveTape(asyncCallId, 0, error ?? 'SpawnJSInterop: the call produced no result');
		                return;
		            }
		            switch (returnType) {
		                case 0: // void
		                    instance.resolveVoid(asyncCallId, error);
		                    break;
		                case 1: // Double
		                    instance.resolveDouble(asyncCallId, ret, error);
		                    break;
		                case 2: // Boolean
		                    instance.resolveBoolean(asyncCallId, ret, error);
		                    break;
		                case 3: // DoubleNullable
		                    instance.resolveDoubleNullable(asyncCallId, ret, error);
		                    break;
		                case 4: // BooleanNullable
		                    instance.resolveBooleanNullable(asyncCallId, ret, error);
		                    break;
		                case 5: // String
		                    instance.resolveString(asyncCallId, ret, error);
		                    break;
		                case 6: // SpawnJSObject
		                    instance.resolveDouble(asyncCallId, ret, error);
		                    break;
		                case 7: // SpawnJSObjectNonNullable
		                    instance.resolveDouble(asyncCallId, ret, error);
		                    break;
		                case 8: // Json
		                    instance.resolveString(asyncCallId, ret, error);
		                    break;
		                case 9: // Int32
		                    instance.resolveInt32(asyncCallId, ret, error);
		                    break;
		                case 10: // Int32Nullable
		                    instance.resolveInt32Nullable(asyncCallId, ret, error);
		                    break;
		                default:
		                    throw new Error(`Unsupported returnType ${returnType}`);
		            }
		        }
		        // The heap views a tape is read through. Kept on the instance - never a page global - and rebuilt when the
		        // heap buffer changes: growth detaches it, and a shared (threaded) heap's buffer does not detach but can be
		        // shorter than the memory, so end is checked too.
		        static _tapeViews(instance, end) {
		            var buffer = instance.getHeap();
		            if (buffer.byteLength < end) {
		                buffer = instance.heapBuffer = SpawnJSInterop.wasmMemoryBuffer(instance.dotnet);
		                instance.heapBufferSize = buffer.byteLength;
		            }
		            var views = instance.tapeViews;
		            if (!views || views.buffer !== buffer) {
		                views = instance.tapeViews = { buffer, f64: new Float64Array(buffer), i32: new Int32Array(buffer), u16: new Uint16Array(buffer) };
		            }
		            return views;
		        }
		        // Reads a call frame: header, then one tagged value per argument, each passed through the revivers as the
		        // v2 argument array was.
		        static _tapeReadCall(instance, address, length, dotnetId) {
		            var views = SpawnJSInterop._tapeViews(instance, address + length);
		            var f64 = views.f64;
		            var p = address >>> 3;
		            var methodIndex = f64[p];
		            var returnType = f64[p + 1];
		            var argCount = f64[p + 2];
		            // one reader per call: a nested call (a reviver can run .Net) gets its own
		            var reader = { instance, dotnetId, address, length, views, p: p + 3 };
		            var args = new Array(argCount);
		            for (var i = 0; i < argCount; i++) {
		                var value = SpawnJSInterop._tapeRead(reader);
		                args[i] = SpawnJSInterop.reviveValue(i, value === SpawnJSInterop._tapeAbsent ? undefined : value, false);
		            }
		            // then the definitions of any schema the result is written by (JSTape.WriteSchemaDefinitions)
		            var end = (address + length) >>> 3;
		            while (reader.p < end) SpawnJSInterop._tapeReadSchemaDefinition(reader);
		            var target = SpawnJSInterop._methodMap[methodIndex];
		            if (!target) throw new Error(`SpawnJSInterop: no method at index ${methodIndex}`);
		            return { target, returnType, args };
		        }
		        // Reads one tagged value at reader.p and advances it. Object members and array elements go through the
		        // revivers with their key, as v2's per-property set did.
		        static _tapeRead(reader) {
		            // a reviver can run .Net (a heap view refresh reports the detach), which can grow the heap
		            if (reader.views.buffer.detached) reader.views = SpawnJSInterop._tapeViews(reader.instance, reader.address + reader.length);
		            var f64 = reader.views.f64;
		            var tag = f64[reader.p++];
		            switch (tag) {
		                case 0: return undefined;
		                case 1: return null;
		                case 2: return f64[reader.p++];
		                case 3: return f64[reader.p++] !== 0;
		                case 4: return SpawnJSInterop._tapeReadChars(reader);
		                case 5: return SpawnJSInterop.spawnJSObjectGet(f64[reader.p++]);
		                case 6: {
		                    var callbackId = f64[reader.p++];
		                    var once = f64[reader.p++] !== 0;
		                    // the schemas its arguments are written by (defined after this frame's arguments when new)
		                    var argumentCount = f64[reader.p++];
		                    var argumentSchemas = new Array(argumentCount);
		                    for (var i = 0; i < argumentCount; i++) argumentSchemas[i] = f64[reader.p++];
		                    return SpawnJSInterop._callbackFunction(reader.dotnetId, callbackId, once, argumentSchemas);
		                }
		                case 8: return SpawnJSInterop._tapeAbsent;
		                case 9: {
		                    var names = reader.instance.tapeShapes?.[f64[reader.p]];
		                    if (!names) throw new Error(`SpawnJSInterop: unknown tape shape ${f64[reader.p]}`);
		                    reader.p++;
		                    var obj = {};
		                    for (var i = 0; i < names.length; i++) {
		                        var value = SpawnJSInterop._tapeRead(reader);
		                        if (value !== SpawnJSInterop._tapeAbsent) obj[names[i]] = SpawnJSInterop.reviveValue(names[i], value, false);
		                    }
		                    return obj;
		                }
		                case 10: {
		                    // a shape definition - kept per instance, since each runtime numbers its own - then the value it
		                    // precedes. The same definition can arrive again until .Net knows a call carrying it completed.
		                    var shapeId = f64[reader.p++];
		                    var count = f64[reader.p++];
		                    var names = new Array(count);
		                    for (var i = 0; i < count; i++) names[i] = SpawnJSInterop._tapeReadChars(reader);
		                    (reader.instance.tapeShapes ??= [])[shapeId] = names;
		                    return SpawnJSInterop._tapeRead(reader);
		                }
		                case 11: {
		                    var count = f64[reader.p++];
		                    var array = new Array(count);
		                    for (var i = 0; i < count; i++) {
		                        var value = SpawnJSInterop._tapeRead(reader);
		                        array[i] = SpawnJSInterop.reviveValue(i, value === SpawnJSInterop._tapeAbsent ? undefined : value, false);
		                    }
		                    return array;
		                }
		                case 12: {
		                    var ctor = SpawnJSInterop.TapeNumberCtors[f64[reader.p++]];
		                    var count = f64[reader.p++];
		                    var view = new ctor(reader.views.buffer, reader.p * 8, count);
		                    reader.p += (count * ctor.BYTES_PER_ELEMENT + 7) >>> 3;
		                    // a plain Array, as element-by-element writing produced; a TypedArray stays opt in
		                    return Array.from(view);
		                }
		                case 14: {
		                    var count = reader.views.f64[reader.p++];
		                    var record = {};
		                    for (var i = 0; i < count; i++) {
		                        var key = SpawnJSInterop._tapeReadChars(reader);
		                        var value = SpawnJSInterop._tapeRead(reader);
		                        record[key] = SpawnJSInterop.reviveValue(key, value === SpawnJSInterop._tapeAbsent ? undefined : value, false);
		                    }
		                    return record;
		                }
		                case 15: {
		                    var reviver = SpawnJSInterop._methodMap[reader.views.f64[reader.p++]];
		                    if (!reviver) throw new Error('SpawnJSInterop: tape reviver not found');
		                    // (key, value, directCall) - the v2 property reviver convention; there is no property key here
		                    return reviver(null, SpawnJSInterop._tapeRead(reader), true);
		                }
		                case 13: {
		                    var f = reader.views.f64;
		                    var viewType = f[reader.p], offset = f[reader.p + 1], count = f[reader.p + 2], copy = f[reader.p + 3] !== 0;
		                    reader.p += 4;
		                    return SpawnJSInterop._heapView(reader.dotnetId, viewType, offset, count, copy);
		                }
		                default: throw new Error(`SpawnJSInterop: unknown tape tag ${tag} at cell ${reader.p - 1}`);
		            }
		        }
		        // length, then UTF-16 code units padded to a cell
		        static _tapeReadChars(reader) {
		            var length = reader.views.f64[reader.p++];
		            var value = SpawnJSInterop._tapeString(reader.views.u16, reader.p * 4, length);
		            reader.p += (length + 3) >>> 2;
		            return value;
		        }
		        // String.fromCharCode keeps every UTF-16 code unit exactly - a lone surrogate included, which a TextDecoder
		        // would replace. Chunked, because apply() has an argument count limit.
		        static _tapeString(u16, index, length) {
		            if (length <= 1024) return String.fromCharCode.apply(null, u16.subarray(index, index + length));
		            var parts = [];
		            for (var i = 0; i < length; i += 1024) {
		                parts.push(String.fromCharCode.apply(null, u16.subarray(index + i, index + Math.min(i + 1024, length))));
		            }
		            return parts.join('');
		        }
		        // ---- results: written back by the schema .Net reads them with (JSSchema.cs, JSTapeReader.cs) ----
		        // Ids 0-10 are the built-in ReturnType kinds; composite schemas are defined per instance, after a call's arguments.
		        static _builtinSchemas = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10].map(kind => Object.freeze({ kind }));
		        // thrown by a writer over .Net memory that is out of room (only a string can be; it is written again)
		        static _tapeOverflow = Object.freeze({ tapeOverflow: true });
		        static _tapeSchema(instance, id) {
		            if (id <= 10) return SpawnJSInterop._builtinSchemas[id];
		            var schema = instance.tapeSchemas?.[id];
		            if (!schema) throw new Error(`SpawnJSInterop: unknown tape schema ${id}`);
		            return schema;
		        }
		        // TagSchema, id, kind, then per kind - member / element schemas are ids, resolved when a value is written, so a
		        // schema can refer to one defined after it, or to itself
		        static _tapeReadSchemaDefinition(reader) {
		            if (reader.views.buffer.detached) reader.views = SpawnJSInterop._tapeViews(reader.instance, reader.address + reader.length);
		            var f64 = reader.views.f64;
		            var tag = f64[reader.p++];
		            if (tag !== 16) throw new Error(`SpawnJSInterop: expected a tape schema definition, found tag ${tag}`);
		            var id = f64[reader.p++];
		            var schema = { kind: f64[reader.p++] };
		            switch (schema.kind) {
		                case 16: {
		                    var count = f64[reader.p++];
		                    schema.names = new Array(count);
		                    for (var i = 0; i < count; i++) schema.names[i] = SpawnJSInterop._tapeReadChars(reader);
		                    schema.members = new Array(count);
		                    for (var i = 0; i < count; i++) schema.members[i] = reader.views.f64[reader.p++];
		                    break;
		                }
		                case 20: {
		                    var count = f64[reader.p++];
		                    schema.members = new Array(count);
		                    for (var i = 0; i < count; i++) schema.members[i] = f64[reader.p++];
		                    break;
		                }
		                case 17: case 19: schema.element = f64[reader.p++]; break;
		                case 18: schema.numberKind = f64[reader.p++]; break;
		            }
		            (reader.instance.tapeSchemas ??= [])[id] = schema;
		        }
		        // Writes a call's result back over its own frame. A built-in kind goes straight into .Net memory (only a string
		        // can outgrow the frame's segment); a composite is written into Javascript memory first, then copied - it can
		        // hold references and run getters, so it is written exactly once. A result that does not fit is held for
		        // _spawnJSInteropCallResult, and the return value is minus its size.
		        static _tapeWriteResult(instance, schemaId, ret, address, capacity) {
		            var schema = SpawnJSInterop._tapeSchema(instance, schemaId);
		            if (schema.kind === 0) return 0;
		            if (schemaId <= 10) {
		                var views = SpawnJSInterop._tapeViews(instance, address + capacity);
		                var w = { buffer: views.buffer, f64: views.f64, i32: views.i32, u16: views.u16, p: address >>> 3, end: (address + capacity) >>> 3, scratch: false };
		                try {
		                    SpawnJSInterop._tapeEncode(instance, w, schema, ret);
		                    return (w.p - (address >>> 3)) * 8;
		                } catch (ex) {
		                    if (ex !== SpawnJSInterop._tapeOverflow) throw ex;
		                }
		            }
		            var s = SpawnJSInterop._tapeScratchWriter(instance);
		            try {
		                SpawnJSInterop._tapeEncode(instance, s, schema, ret);
		                var bytes = s.p * 8;
		                if (bytes <= capacity) {
		                    var heap = SpawnJSInterop._tapeViews(instance, address + bytes);
		                    new Uint8Array(heap.buffer, address, bytes).set(new Uint8Array(s.buffer, 0, bytes));
		                    return bytes;
		                }
		                instance.tapePendingResult = new Uint8Array(s.buffer.slice(0, bytes));
		                return -bytes;
		            } finally {
		                SpawnJSInterop._tapeScratchRelease(instance, s);
		            }
		        }
		        // encodes a result and holds it for _spawnJSInteropCallResult; returns its size
		        static _tapeHoldResult(instance, schema, value) {
		            var s = SpawnJSInterop._tapeScratchWriter(instance);
		            try {
		                SpawnJSInterop._tapeEncode(instance, s, schema, value);
		                instance.tapePendingResult = new Uint8Array(s.buffer.slice(0, s.p * 8));
		                return s.p * 8;
		            } finally {
		                SpawnJSInterop._tapeScratchRelease(instance, s);
		            }
		        }
		        // Javascript-side result buffers, pooled per instance (a nested call's result uses its own)
		        static _tapeScratchWriter(instance) {
		            var w = instance.tapeScratch?.pop();
		            if (!w) {
		                w = { scratch: true, p: 0 };
		                SpawnJSInterop._tapeScratchResize(w, 512);
		            }
		            w.p = 0;
		            return w;
		        }
		        static _tapeScratchRelease(instance, w) {
		            // a very large one is dropped rather than kept for the life of the page
		            if (w.end <= 1 << 20) (instance.tapeScratch ??= []).push(w);
		        }
		        static _tapeScratchResize(w, cells) {
		            var buffer = new ArrayBuffer(cells * 8);
		            if (w.buffer) new Uint8Array(buffer).set(new Uint8Array(w.buffer, 0, w.p * 8));
		            w.buffer = buffer;
		            w.f64 = new Float64Array(buffer);
		            w.i32 = new Int32Array(buffer);
		            w.u16 = new Uint16Array(buffer);
		            w.end = cells;
		        }
		        static _tapeNeed(w, cells) {
		            if (w.p + cells <= w.end) return;
		            if (!w.scratch) throw SpawnJSInterop._tapeOverflow;
		            SpawnJSInterop._tapeScratchResize(w, Math.max(w.end * 2, w.p + cells));
		        }
		        // One value by its schema. The built-in kinds convert exactly as v2's typed returns did: null/undefined read
		        // as 0 / false, a number is stored through a Float64Array (ToNumber) and an int through an Int32Array (ToInt32).
		        // A composite reads each member / element with that member's schema - what v2's per-property Get<T> read.
		        static _tapeEncode(instance, w, schema, v) {
		            var isNull = v === null || v === undefined;
		            switch (schema.kind) {
		                case 0: return;
		                case 1:
		                    SpawnJSInterop._tapeNeed(w, 1);
		                    w.f64[w.p++] = isNull ? 0 : v;
		                    return;
		                case 2:
		                    SpawnJSInterop._tapeNeed(w, 1);
		                    w.f64[w.p++] = v ? 1 : 0;
		                    return;
		                case 3:
		                    if (isNull) { SpawnJSInterop._tapeNeed(w, 1); w.f64[w.p++] = 1; return; }
		                    SpawnJSInterop._tapeNeed(w, 2);
		                    w.f64[w.p++] = 2;
		                    w.f64[w.p++] = v;
		                    return;
		                case 4:
		                    if (isNull) { SpawnJSInterop._tapeNeed(w, 1); w.f64[w.p++] = 1; return; }
		                    SpawnJSInterop._tapeNeed(w, 2);
		                    w.f64[w.p++] = 3;
		                    w.f64[w.p++] = v ? 1 : 0;
		                    return;
		                case 5:
		                    if (!isNull && typeof v !== 'string') v = Object(v).toString();
		                    SpawnJSInterop._tapeEncodeString(w, isNull ? null : v);
		                    return;
		                case 6: case 7:
		                    SpawnJSInterop._tapeNeed(w, 1);
		                    w.f64[w.p++] = SpawnJSInterop.spawnJSObjectHold(v);
		                    return;
		                case 8:
		                    SpawnJSInterop._tapeEncodeString(w, JSON.stringify(v));
		                    return;
		                case 9:
		                    SpawnJSInterop._tapeNeed(w, 1);
		                    w.i32[w.p * 2] = isNull ? 0 : v;
		                    w.p++;
		                    return;
		                case 10:
		                    if (isNull) { SpawnJSInterop._tapeNeed(w, 1); w.f64[w.p++] = 1; return; }
		                    SpawnJSInterop._tapeNeed(w, 2);
		                    w.f64[w.p] = 2;
		                    w.i32[(w.p + 1) * 2] = v;
		                    w.p += 2;
		                    return;
		                case 16: {
		                    if (isNull) { SpawnJSInterop._tapeNeed(w, 1); w.f64[w.p++] = 1; return; }
		                    SpawnJSInterop._tapeNeed(w, 1);
		                    w.f64[w.p++] = 9;
		                    var names = schema.names, members = schema.members;
		                    for (var i = 0; i < names.length; i++) SpawnJSInterop._tapeEncode(instance, w, SpawnJSInterop._tapeSchema(instance, members[i]), v[names[i]]);
		                    return;
		                }
		                case 17: {
		                    if (isNull) { SpawnJSInterop._tapeNeed(w, 1); w.f64[w.p++] = 1; return; }
		                    var count = Number(v.length) || 0;
		                    SpawnJSInterop._tapeNeed(w, 2);
		                    w.f64[w.p++] = 11;
		                    w.f64[w.p++] = count;
		                    var element = SpawnJSInterop._tapeSchema(instance, schema.element);
		                    for (var i = 0; i < count; i++) SpawnJSInterop._tapeEncode(instance, w, element, v[i]);
		                    return;
		                }
		                case 18: {
		                    if (isNull) { SpawnJSInterop._tapeNeed(w, 1); w.f64[w.p++] = 1; return; }
		                    var count = Number(v.length) || 0;
		                    var int32 = schema.numberKind === 9;
		                    var cells = int32 ? (count + 1) >>> 1 : count;
		                    SpawnJSInterop._tapeNeed(w, 2 + cells);
		                    w.f64[w.p++] = 12;
		                    w.f64[w.p++] = count;
		                    // element by element, not typedArray.set(): an undefined element must read as 0, as Get<T> read it
		                    if (int32) {
		                        var view = new Int32Array(w.buffer, w.p * 8, count);
		                        for (var i = 0; i < count; i++) { var e = v[i]; view[i] = e === null || e === undefined ? 0 : e; }
		                    } else {
		                        var view = new Float64Array(w.buffer, w.p * 8, count);
		                        for (var i = 0; i < count; i++) { var e = v[i]; view[i] = e === null || e === undefined ? 0 : e; }
		                    }
		                    w.p += cells;
		                    return;
		                }
		                case 19: {
		                    if (isNull) { SpawnJSInterop._tapeNeed(w, 1); w.f64[w.p++] = 1; return; }
		                    // own enumerable keys - inherited ones belong to the prototype chain, not the record
		                    var keys = Object.keys(v);
		                    SpawnJSInterop._tapeNeed(w, 2);
		                    w.f64[w.p++] = 14;
		                    w.f64[w.p++] = keys.length;
		                    var element = SpawnJSInterop._tapeSchema(instance, schema.element);
		                    for (var i = 0; i < keys.length; i++) {
		                        SpawnJSInterop._tapeEncodeChars(w, keys[i]);
		                        SpawnJSInterop._tapeEncode(instance, w, element, v[keys[i]]);
		                    }
		                    return;
		                }
		                case 20: {
		                    if (isNull) { SpawnJSInterop._tapeNeed(w, 1); w.f64[w.p++] = 1; return; }
		                    var members = schema.members;
		                    SpawnJSInterop._tapeNeed(w, 2);
		                    w.f64[w.p++] = 11;
		                    w.f64[w.p++] = members.length;
		                    for (var i = 0; i < members.length; i++) SpawnJSInterop._tapeEncode(instance, w, SpawnJSInterop._tapeSchema(instance, members[i]), v[i]);
		                    return;
		                }
		                case 21: {
		                    if (isNull) { SpawnJSInterop._tapeNeed(w, 1); w.f64[w.p++] = 1; return; }
		                    var bytes = v instanceof ArrayBuffer ? new Uint8Array(v)
		                        : ArrayBuffer.isView(v) ? new Uint8Array(v.buffer, v.byteOffset, v.byteLength)
		                        : null;
		                    if (!bytes) throw new TypeError('SpawnJSInterop: expected an ArrayBuffer or ArrayBufferView');
		                    var cells = (bytes.length + 7) >>> 3;
		                    SpawnJSInterop._tapeNeed(w, 2 + cells);
		                    w.f64[w.p++] = 12;
		                    w.f64[w.p++] = bytes.length;
		                    new Uint8Array(w.buffer, w.p * 8, bytes.length).set(bytes);
		                    w.p += cells;
		                    return;
		                }
		            }
		            throw new Error(`SpawnJSInterop: unsupported tape schema kind ${schema.kind}`);
		        }
		        // null, or tag, length, UTF-16 code units
		        static _tapeEncodeString(w, value) {
		            if (value === null || value === undefined) {
		                SpawnJSInterop._tapeNeed(w, 1);
		                w.f64[w.p++] = 1;
		                return;
		            }
		            SpawnJSInterop._tapeNeed(w, 1);
		            w.f64[w.p++] = 4;
		            SpawnJSInterop._tapeEncodeChars(w, value);
		        }
		        // length, UTF-16 code units padded to a cell
		        static _tapeEncodeChars(w, value) {
		            var length = value.length;
		            SpawnJSInterop._tapeNeed(w, 1 + ((length + 3) >>> 2));
		            w.f64[w.p++] = length;
		            var u16 = w.u16;
		            var index = w.p * 4;
		            for (var i = 0; i < length; i++) u16[index + i] = value.charCodeAt(i);
		            w.p += (length + 3) >>> 2;
		        }
		        // refreshes the method map by looking for any new methods and adds them
		        // JSImport
		        // string[] _refreshMethodMap();
		        static refreshMethodMap() {
		            var changed = false;
		            var keys = Reflect.ownKeys(SpawnJSInterop);
		            for (const pName of keys) {
		                if (SpawnJSInterop._methodMapNames.indexOf(pName) !== -1) continue;
		                var propVal = SpawnJSInterop[pName];
		                if (typeof propVal === 'function') {
		                    var fn = propVal.bind(SpawnJSInterop);
		                    changed = true;
		                    SpawnJSInterop._methodMap.push(fn);
		                    SpawnJSInterop._methodMapNames.push(pName);
		                    if (pName.indexOf('__reviver') === 0) {
		                        SpawnJSInterop._revivers.push(fn);
		                    } else if (pName.indexOf('__replacer') === 0) {
		                        SpawnJSInterop._replacers.push(fn);
		                    }
		                }
		            }
		            if (changed) {
		                // notify existing instances
		                for (const dotnetIdExisting in SpawnJSInterop._instances) {
		                    if (Object.hasOwn(SpawnJSInterop._instances, dotnetIdExisting)) {
		                        var existingInfo = SpawnJSInterop._instances[dotnetIdExisting];
		                        try {
		                            existingInfo.onMethodAdded();
		                        } catch { }
		                    }
		                }
		            }
		            return SpawnJSInterop._methodMapNames;
		        }
		        // JSImport
		        // void _releaseCallback(double dotnetId, double callbackId);
		        static releaseCallback(dotnetId, callbackId) {
		            var callbackIdPair = `${dotnetId}_${callbackId}`;
		            delete SpawnJSInterop._callbacks[callbackIdPair];
		        }
		        // removes the object from the hold and returns it
		        // JSImport
		        // void SpawnJSObjectRelease(double sjsId);
		        // bool SpawnJSObjectReleaseBoolean(double sjsId);
		        // double SpawnJSObjectReleaseDouble(double sjsId);
		        // int SpawnJSObjectReleaseInt32(double sjsId);
		        // bool? SpawnJSObjectReleaseBooleanNullable(double sjsId);
		        // int? SpawnJSObjectReleaseInt32Nullable(double sjsId);
		        // double? SpawnJSObjectReleaseDoubleNullable(double sjsId);
		        static spawnJSObjectRelease(sjsId) {
		            var ret = SpawnJSInterop.spawnJSObjectGet(sjsId);
		            delete SpawnJSInterop.spawnJSObjects[sjsId];
		            if (SpawnJSInterop.verbose) console.log('spawnJSObjectRelease. Count:', Object.keys(SpawnJSInterop.spawnJSObjects).length, 'Id:', sjsId);
		            return ret;
		        }
		        // removes the object from the hold, JSON.stringifies it and returns it
		        // JSImport
		        // string SpawnJSObjectReleaseJson(double sjsId);
		        static spawnJSObjectReleaseAsJson(sjsId) {
		            var ret = SpawnJSInterop.spawnJSObjectGet(sjsId);
		            delete SpawnJSInterop.spawnJSObjects[sjsId];
		            return JSON.stringify(ret);
		        }
		        // returns true if the item id exists in the hold
		        // JSImport
		        // bool SpawnJSObjectHoldExists(double sjsId);
		        static spawnJSObjectHoldExists(sjsId) {
		            switch (sjsId) {
		                case -1: return true;
		                case -2: return true;
		                case -3: return true;
		                case -4: return true;
		                case -5: return true;
		            }
		            return sjsId in SpawnJSInterop.spawnJSObjects;
		        }
		        // returns string
		        // JSImport
		        // string _getTypeInfo(double sjsId);
		        static getTypeInfo(sjsId) {
		            var obj = SpawnJSInterop.spawnJSObjectGet(sjsId);
		            var jsClass = Object.prototype.toString.call(obj).split(' ')[1].slice(0, -1);
		            var jsType = typeof (obj);
		            return `${jsType} ${jsClass}`;
		        }

		        // **************************************************************************************
		        // SpawnJSObjectReference imports
		        // Note: only `string key` imports shown. Also exists: `double key`, `int key`
		        // **************************************************************************************

		        // property info
		        // returns string or null if the property was not found
		        // JSImport
		        // string _propertyTypeInfo(double sjsId, string key);
		        static propertyTypeInfo(sjsId, key) {
		            var obj = SpawnJSInterop.spawnJSObjectGet(sjsId);
		            var { parent, propertyName, shortCircuit } = SpawnJSInterop.pathObjectInfo(obj, key);
		            if (shortCircuit) return null;
		            if (!SpawnJSInterop._in(propertyName, parent)) return null;
		            var value = parent[propertyName];
		            var jsClass = Object.prototype.toString.call(value).split(' ')[1].slice(0, -1);
		            var jsType = typeof (value);
		            return `${jsType} ${jsClass}`;
		        }
		        // deletes property
		        // JSImport
		        // bool _propertyDelete(double sjsId, string key);
		        static propertyDelete(sjsId, key) {
		            try {
		                var obj = SpawnJSInterop.spawnJSObjectGet(sjsId);
		                if (obj === void 0 || obj === null) throw new Error('obj null or undefined');
		                var { parent, propertyName, shortCircuit } = SpawnJSInterop.pathObjectInfo(obj, key);
		                if (shortCircuit) return true;
		                return delete parent[propertyName];
		            } catch (ex) {
		                throw SpawnJSInterop._thrown(ex);
		            }
		        }
		        // returns bool if the key is in the target
		        // JSImport
		        // bool _propertyIn(double sjsId, string key);
		        static propertyIn(sjsId, key) {
		            try {
		                var obj = SpawnJSInterop.spawnJSObjectGet(sjsId);
		                if (obj === void 0 || obj === null) throw new Error('obj null or undefined');
		                var { parent, propertyName, shortCircuit } = SpawnJSInterop.pathObjectInfo(obj, key);
		                if (shortCircuit) return false;
		                return SpawnJSInterop._in(propertyName, parent);
		            } catch (ex) {
		                throw SpawnJSInterop._thrown(ex);
		            }
		        }
		        // get a property
		        // InteropCall (dispatched through the call tape)
		        static propertyGet(sjsId, key) {
		            var ret = undefined;
		            var obj = SpawnJSInterop.spawnJSObjectGet(sjsId);
		            var pathInfo = SpawnJSInterop.pathObjectInfo(obj, key);
		            if (pathInfo.shortCircuit) return ret;
		            return SpawnJSInterop._bound(pathInfo.target, pathInfo.parent);
		        }
		        // A function is handed out bound to the object it was read from. A callable object whose prototype was replaced (the
		        // tokenizers, models and pipelines of Transformers.js) has no bind, and a bound copy would lack its members: it is
		        // handed out itself.
		        static _bound(value, parent) {
		            return typeof value === 'function' && typeof value.bind === 'function' ? value.bind(parent) : value;
		        }
		        // set property
		        // InteropCall (dispatched through the call tape)
		        static propertySet(sjsId, key, value) {
		            var obj = SpawnJSInterop.spawnJSObjectGet(sjsId);
		            if (obj === void 0 || obj === null) throw new Error('obj null or undefined');
		            var { parent, propertyName, shortCircuit } = SpawnJSInterop.pathObjectInfo(obj, key);
		            if (shortCircuit) return;
		            // revivers
		            value = SpawnJSInterop.reviveValue(propertyName, value, false);
		            parent[propertyName] = value;
		        }
		        // A view of - or with copy, a copy of - .Net memory. A live view carries its _heapViewInfo so the heap view
		        // reviver can rebuild it after the heap grows. Built when the tape reads a TagHeapView.
		        static _heapView(dotnetId, viewType, offset, length, copy) {
		            // create the heapView meta data
		            var heapViewInfo = { dotnetId, viewType, offset, length, copy };
		            // viewType is an INDEX into HeapViewCtors, and index 0 (BigInt64Array) is a real value - a
		            // falsy check would read it as "missing" and silently rewrite it. The default is the
		            // Uint8Array index, not its name: this value is used as an index, never as a lookup key.
		            if (heapViewInfo.viewType === undefined || heapViewInfo.viewType === null) heapViewInfo.viewType = 10;
		            heapViewInfo.instance = SpawnJSInterop.getInstace(heapViewInfo.dotnetId);
		            heapViewInfo.dotnet = SpawnJSInterop.spawnJSObjectGet(heapViewInfo.dotnetId);
		            heapViewInfo.sizeHistory = [];
		            heapViewInfo.ctor = SpawnJSInterop.getArrayBufferViewConstructor(heapViewInfo.viewType);
		            // refresh the heapView
		            return SpawnJSInterop.heapViewRefresh(heapViewInfo);
		        }
		        // The Javascript function that invokes a .Net Callback, created once per callback and reused
		        // .Net gives each instance a pinned buffer that a callback's arguments are written into before it calls .Net
		        // JSImport
		        // void _registerInbound(double dotnetId, double address, int cells);
		        static _registerInbound(dotnetId, address, cells) {
		            // cell 0 carries the offset of the arguments of the callback being called
		            SpawnJSInterop.getInstace(dotnetId).inbound = { address, cells, top: 1 };
		        }
		        // Writes a callback's arguments by their schemas into the instance's inbound buffer, as a stack (a callback can
		        // run inside another), and puts their offset in cell 0. Arguments too large for the space left are held for
		        // _spawnJSInteropCallResult instead, and cell 0 is minus their size. Returns the top to restore afterwards.
		        static _tapeWriteInbound(instance, argumentSchemas, args) {
		            var inbound = instance.inbound;
		            var top = inbound.top;
		            var s = SpawnJSInterop._tapeScratchWriter(instance);
		            try {
		                for (var i = 0; i < argumentSchemas.length; i++) {
		                    SpawnJSInterop._tapeEncode(instance, s, SpawnJSInterop._tapeSchema(instance, argumentSchemas[i]), args[i]);
		                }
		                var views = SpawnJSInterop._tapeViews(instance, inbound.address + inbound.cells * 8);
		                var offset;
		                if (top + s.p <= inbound.cells) {
		                    new Uint8Array(views.buffer, inbound.address + top * 8, s.p * 8).set(new Uint8Array(s.buffer, 0, s.p * 8));
		                    offset = top;
		                    inbound.top = top + s.p;
		                } else {
		                    instance.tapePendingResult = new Uint8Array(s.buffer.slice(0, s.p * 8));
		                    offset = -(s.p * 8);
		                }
		                views.f64[inbound.address >>> 3] = offset;
		            } finally {
		                SpawnJSInterop._tapeScratchRelease(instance, s);
		            }
		            return top;
		        }
		        static _callbackFunction(dotnetId, callbackId, once, argumentSchemas) {
		            if (!callbackId || !dotnetId) {
		                return null;
		            }
		            // get callback id that is globally unique
		            var callbackIdPair = `${dotnetId}_${callbackId}`;
		            // check if it exists and createa new function if not
		            var value = SpawnJSInterop._callbacks[callbackIdPair];
		            if (!value) {
		                value = function (...args) {
		                    // check if the callback has been removed
		                    if (!SpawnJSInterop._callbacks[callbackIdPair]) {
		                        return;
		                    }
		                    // get the SpawnJSRuntime instance's method that is used to report the callback 
		                    var instance = SpawnJSInterop.getInstace(dotnetId);
		                    var { handleCallback } = instance;
		                    // get argsCnt because after when we call handleCallback .Net will write
		                    // the return value to at the end of the array after the last argument (index argsCnt)
		                    // unless the return value should be undefined
		                    var argsCnt = args.length;
		                    // get a temporary hold of the args (released after we notify SpawnJSRuntime)
		                    var argsId = SpawnJSInterop.spawnJSObjectHold(args);
		                    // ⚠️ try/finally, NOT straight-line. .Net deliberately does not release this slot
		                    // itself - that would cost an extra crossing per callback - so the ONLY release is
		                    // here. If handleCallback throws (any exception escaping the .Net handler crosses
		                    // back through here) a straight-line release is SKIPPED and the args array is
		                    // stranded in spawnJSObjects for the life of the page. Same for the `once` cleanup:
		                    // a one-shot callback that threw would never be removed and would keep firing.
		                    // MEASURED 2026-09-02: dumping the table mid-run in the ML demo showed ~30 stranded
		                    // empty arrays alongside the retained adapters.
		                    // the arguments go to .Net memory now, so the call below is the only crossing they need
		                    var inboundTop = SpawnJSInterop._tapeWriteInbound(instance, argumentSchemas ?? [], args);
		                    try {
		                        // notify SpawnJSRuntime with the argsId and the cnt
		                        handleCallback(callbackId, argsId, argsCnt);
		                    } finally {
		                        instance.inbound.top = inboundTop;
		                        // release the args
		                        SpawnJSInterop.spawnJSObjectRelease(argsId);
		                        // if it was a 1 time use callback, release it
		                        if (once) delete SpawnJSInterop._callbacks[callbackIdPair];
		                    }
		                    // return what is in index argsCnt (the designated place .Net will write to if there is a return value)
		                    return args[argsCnt];
		                };
		                SpawnJSInterop._callbacks[callbackIdPair] = value;
		            }
		            return value;
		        }

		        // Interop Calls
		        // Interop calls are calls made indirectly via _spawnJSInteropCall and _spawnJSInteropCallAsync.
		        // Because they go through those methods they can return and recieve any data type the marshallers support

		        // call a property constructor
		        // InteropCall
		        // SpawnJSObjectReference
		        // <double, string, object?[]?, SpawnJSObjectReference>
		        static propertyNewApply(sjsId, key, args) {
		            var ret = undefined;
		            var obj = SpawnJSInterop.spawnJSObjectGet(sjsId);
		            var pathInfo = SpawnJSInterop.pathObjectInfo(obj, key);
		            if (pathInfo.shortCircuit) return ret;
		            var ret = !args ? new pathInfo.target() : new pathInfo.target(...args);
		            return ret;
		        }
		        // call a property constructor
		        // InteropCall
		        // SpawnJSObjectReference
		        // <double, string, ..., T>
		        static propertyNew(sjsId, key, ...args) {
		            var ret = undefined;
		            var obj = SpawnJSInterop.spawnJSObjectGet(sjsId);
		            var pathInfo = SpawnJSInterop.pathObjectInfo(obj, key);
		            if (pathInfo.shortCircuit) return ret;
		            var ret = !args ? new pathInfo.target() : new pathInfo.target(...args);
		            return ret;
		        }
		        // call a property
		        // InteropCall
		        // SpawnJSObjectReference
		        // <double, string, object?[]?, T>
		        static propertyCallApply(sjsId, key, args) {
		            var ret = undefined;
		            var obj = SpawnJSInterop.spawnJSObjectGet(sjsId);
		            var pathInfo = SpawnJSInterop.pathObjectInfo(obj, key);
		            if (pathInfo.shortCircuit) return ret;
		            // Reflect.apply: such a callable object has no apply either (see _bound)
		            return SpawnJSInterop._bound(Reflect.apply(pathInfo.target, pathInfo.parent, args ?? []), pathInfo.parent);
		        }
		        // call a property
		        // InteropCall
		        // SpawnJSObjectReference
		        // <double, string, ..., T>
		        static propertyCall(sjsId, key, ...args) {
		            var ret = undefined;
		            var obj = SpawnJSInterop.spawnJSObjectGet(sjsId);
		            var pathInfo = SpawnJSInterop.pathObjectInfo(obj, key);
		            if (pathInfo.shortCircuit) return ret;
		            // Reflect.apply: such a callable object has no apply either (see _bound)
		            return SpawnJSInterop._bound(Reflect.apply(pathInfo.target, pathInfo.parent, args ?? []), pathInfo.parent);
		        }
		        // useful when .Net Wasm wants to clonme a JSObjectReference or simply convert from one type to another
		        // InteropCall
		        // SpawnJSObjectReference
		        // <TIn, TResult>
		        static returnMe(value) {
		            return value;
		        }
		        // InteropCall
		        // ByteArrayMarshaller
		        // <double, SpawnJSObjectReference, double, double, double, VoidType>
		        static writeArrayBufferViewToHeap(dotnetId, arrayBufferView, srcOffset, destOffset, byteLength) {
		            if (!arrayBufferView) throw new Error('writeArrayBufferViewToHeap arrayBufferView is required');
		            if (byteLength === 0) return 0;
		            var srcLength = arrayBufferView.byteLength;
		            if (byteLength == -1) byteLength = srcLength;
		            if (byteLength < -1) throw new Error('Invalid byteLength');
		            // get the .Net heap
		            var instance = SpawnJSInterop.getInstace(dotnetId);
		            var buffer = instance.getHeap();
		            var bufferView = new Uint8Array(buffer, destOffset, byteLength);
		            // get a view of the exact source we want
		            var offset = arrayBufferView.byteOffset + srcOffset;
		            var sourceView = new Uint8Array(arrayBufferView.buffer, offset, byteLength);
		            // copy to the .Net heap
		            bufferView.set(sourceView);
		            // return the bytes copied
		            return byteLength;
		        }
		        // called using Call<>
		        // InteropCall
		        // TaskMarshaller
		        // <double, int, SpawnJSObjectReference>
		        static propertySetNewPromise(sjsId, key) {
		            var obj = SpawnJSInterop.spawnJSObjectGet(sjsId);
		            if (obj === void 0 || obj === null) throw new Error('obj null or undefined');
		            var { parent, propertyName, shortCircuit } = SpawnJSInterop.pathObjectInfo(obj, key);
		            if (shortCircuit) return;
		            var promise = SpawnJSInterop.newEasyPromise();
		            parent[propertyName] = promise;
		            return promise;
		        }
		        // called using Call<>
		        // InteropCall
		        // TaskMarshaller
		        // <double, string, VoidType>
		        static propertySetResolvedPromise(sjsId, key, value) {
		            var obj = SpawnJSInterop.spawnJSObjectGet(sjsId);
		            if (obj === void 0 || obj === null) throw new Error('obj null or undefined');
		            var { parent, propertyName, shortCircuit } = SpawnJSInterop.pathObjectInfo(obj, key);
		            if (shortCircuit) return;
		            parent[propertyName] = Promise.resolve(value);
		        }
		        // called using Call<>
		        // InteropCall
		        // TaskMarshaller
		        // <double, string, string, VoidType>
		        static propertySetRejectedPromise(sjsId, key, value) {
		            var obj = SpawnJSInterop.spawnJSObjectGet(sjsId);
		            if (obj === void 0 || obj === null) throw new Error('obj null or undefined');
		            var { parent, propertyName, shortCircuit } = SpawnJSInterop.pathObjectInfo(obj, key);
		            if (shortCircuit) return;
		            parent[propertyName] = Promise.reject(value);
		        }
		        // InteropCall
		        // SpawnJSRuntime
		        // <double, long>
		        static getHeapSize(dotnetId) {
		            var instance = SpawnJSInterop.getInstace(dotnetId);
		            var buffer = instance.getHeap();
		            return buffer.byteLength;
		        }
		        // full ? strict equality : loose equality
		        // InteropCall
		        // SpawnJSRuntime
		        // <T1, T2, bool, bool>
		        static objectEquals(obj1, obj2, full) {
		            return full ? obj1 === obj2 : obj1 == obj2;
		        }

		        static detachedEventCheck() {
		            for (const dotnetIdExisting in SpawnJSInterop._instances) {
		                if (Object.hasOwn(SpawnJSInterop._instances, dotnetIdExisting)) {
		                    var instanceInfo = SpawnJSInterop._instances[dotnetIdExisting];
		                    instanceInfo.getHeap();
		                }
		            }
		        }
		        static getInstace(dotnetId) {
		            return SpawnJSInterop._instances[dotnetId];
		        }
		        static _getInstaceFromDotNet(dotnet) {
		            for (const dotnetIdExisting in SpawnJSInterop._instances) {
		                if (Object.hasOwn(SpawnJSInterop._instances, dotnetIdExisting)) {
		                    var existingInfo = SpawnJSInterop._instances[dotnetIdExisting];
		                    if (existingInfo.dotnet == dotnet) {
		                        return existingInfo;
		                    }
		                }
		            }
		        }
		        static __replacerJson(key, value, directCall) {
		            if (directCall) value = JSON.stringify(value);
		            return value;
		        }
		        static __reviverJson(key, value, directCall) {
		            if (directCall) value = JSON.parse(value);
		            return value;
		        }
		        static _unregisterInstance(dotnetId) {
		            delete SpawnJSInterop._instances[dotnetId];
		        }
		        static _getMappedMethodNames() {
		            return SpawnJSInterop._methodMapNames;
		        }
		        // array of { name, reviver }
		        static registerReplacers(replacers) {
		            var cnt = 0;
		            if (!replacers) return cnt;
		            for (var replacerObj of replacers) {
		                var succ = SpawnJSInterop.registerReplacer(replacerObj.name, replacerObj.replacer);
		                if (succ) cnt++;
		            }
		            return cnt;
		        }
		        static registerReplacer(name, replacer) {
		            if (name.indexOf('__replacer') !== 0) throw new Error('Replacer names must start with __replacer');
		            if (SpawnJSInterop[name]) {
		                // already exists. fail quitely as it could just mean another app loaded that uses the same replacers
		                return false;
		            }
		            SpawnJSInterop[name] = replacer;
		            SpawnJSInterop.refreshMethodMap();
		            return true;
		        }
		        // array of { name, reviver }
		        static registerRevivers(revivers) {
		            var cnt = 0;
		            if (!revivers) return cnt;
		            for (var reviverObj of revivers) {
		                var succ = SpawnJSInterop.registerReviver(reviverObj.name, reviverObj.reviver);
		                if (succ) cnt++;
		            }
		            return cnt;
		        }
		        static registerReviver(name, reviver) {
		            if (name.indexOf('__reviver') !== 0) throw new Error('Reviver names must start with __reviver');
		            if (SpawnJSInterop[name]) {
		                // already exists. fail quitely as it could just mean another app loaded that uses the same revivers
		                return false;
		            }
		            SpawnJSInterop[name] = reviver;
		            SpawnJSInterop.refreshMethodMap();
		            return true;
		        }
		        // puts objectToHold (value of ANY type) into spawnJSObjects and returns the id
		        // the object will stay held until released and it must be released to prevent memory leaks
		        static spawnJSObjectHold(objectToHold) {
		            if (objectToHold === globalThis) return -1;
		            if (objectToHold === undefined) return -2;
		            if (objectToHold === null) return -3;
		            if (objectToHold === SpawnJSInterop.spawnJSObjects) return -4;
		            if (objectToHold === SpawnJSInterop) return -5;
		            var sjsId = ++SpawnJSInterop._sjsObjectIdNext;
		            SpawnJSInterop.spawnJSObjects[sjsId] = objectToHold;
		            if (SpawnJSInterop.verbose) console.log('spawnJSObjectHold. Count:', Object.keys(SpawnJSInterop.spawnJSObjects).length, 'Id:', sjsId, 'Object:', objectToHold);
		            return sjsId;
		        }
		        // get an object from the hold
		        static spawnJSObjectGet(sjsId) {
		            switch (sjsId) {
		                case -1: return globalThis;
		                case -2: return undefined;
		                case -3: return null;
		                case -4: return SpawnJSInterop.spawnJSObjects;
		                case -5: return SpawnJSInterop;
		            }
		            if (!SpawnJSInterop.spawnJSObjectHoldExists(sjsId)) {
		                throw new Error('SpawnJSObjectGet object not found.');
		            }
		            var ret = SpawnJSInterop.spawnJSObjects[sjsId];
		            // passive revive (allows things like refreshing heap views)
		            ret = SpawnJSInterop.reviveValue(null, ret, false);
		            return ret;
		        }// get an obejct from the hold and replace it with a new one
		        static spawnJSObjectGetAndReplace(sjsId, newValue) {
		            switch (sjsId) {
		                case -1: return globalThis;
		                case -2: return undefined;
		                case -3: return null;
		                case -4: return SpawnJSInterop.spawnJSObjects;
		                case -5: return SpawnJSInterop;
		            }
		            if (!SpawnJSInterop.spawnJSObjectHoldExists(sjsId)) {
		                throw new Error('SpawnJSObjectGet object not found.');
		            }
		            var ret = SpawnJSInterop.spawnJSObjects[sjsId];
		            SpawnJSInterop.spawnJSObjects[sjsId] = newValue;
		            return ret;
		        }
		        static heapViewRefresh(heapViewInfo) {
		            var needsCreate = !heapViewInfo.buffer;
		            var needsRefresh = !heapViewInfo.buffer || heapViewInfo.buffer.detached;
		            if (needsRefresh) {
		                var instance = SpawnJSInterop.getInstace(heapViewInfo.dotnetId);
		                heapViewInfo.buffer = instance.getHeap();
		                var value = null;
		                var length = heapViewInfo.length === -1 ? /* entire buffer */ heapViewInfo.buffer.byteLength - heapViewInfo.offset : heapViewInfo.length;
		                if (heapViewInfo.viewType === 13) {
		                    // ArrayBuffer requested
		                    if (heapViewInfo.copy) {
		                        // create a copy
		                        value = heapViewInfo.buffer.slice(heapViewInfo.offset, heapViewInfo.offset + length);
		                    } else {
		                        // can't use offet and length when not copying the heap asn ArrayBuffer view
		                        if (heapViewInfo.offset != 0) throw new Error('Offset and length not supported creating an ArrayBuffer heap view without a copy');
		                        value = heapViewInfo.buffer;
		                    }
		                } else if (heapViewInfo.viewType === 14) {
		                    // SharedArrayBuffer requested
		                    if (heapViewInfo.copy) {
		                        // create a copy
		                        var uint8ArrayHeap = new Uint8Array(heapViewInfo.buffer, heapViewInfo.offset, length);
		                        value = new globalThis.SharedArrayBuffer(length);
		                        var uint8ArrayDest = new Uint8Array(value);
		                        uint8ArrayDest.set(uint8ArrayHeap);
		                    } else {
		                        // can't get a live SharedArrayBuffer view of the heap
		                        throw new Error('Cannot get a live SharedArrayBuffer view of the heap');
		                    }
		                } else {
		                    // ArrayBufferView (TypedArray or DataView)
		                    var liveView = new heapViewInfo.ctor(heapViewInfo.buffer, heapViewInfo.offset, length);
		                    if (!heapViewInfo.copy) value = liveView;
		                    else if (liveView.slice) value = liveView.slice();
		                    // a DataView has no slice(): copy its bytes
		                    else value = new heapViewInfo.ctor(heapViewInfo.buffer.slice(heapViewInfo.offset, heapViewInfo.offset + liveView.byteLength));
		                }
		                // copies do not get (or need) their view refreshed as it will not detach
		                if (!heapViewInfo.copy) value._heapViewInfo = heapViewInfo;
		                heapViewInfo.bufferLength = heapViewInfo.buffer.byteLength;
		                heapViewInfo.sizeHistory.push(heapViewInfo.bufferLength);
		                heapViewInfo.value = value;
		                if (SpawnJSInterop.verbose) {
		                    if (!needsCreate) console.log('Heapview refreshed:', heapViewInfo);
		                    else console.log('Heapview created:', heapViewInfo);
		                }
		            }
		            return heapViewInfo.value;
		        }
		        static getArrayBufferViewConstructor(viewType) {
		            var ctor = SpawnJSInterop.HeapViewCtors[viewType];
		            if (viewType === 13 || viewType === 14) return null;   // ArrayBuffer
		            if (!ctor) throw new Error(`Unsupported or missing ArrayBufferView constructor for enum index: ${viewType}`);
		            return ctor;
		        }
		        static __replacerHeapView(key, value, directCall, reviverConfig) {
		            if (directCall) {
		                if (value && typeof value === 'object' && SpawnJSInterop._in('_heapViewInfo', value)) ;
		            }
		            return value;
		        }
		        static __reviverHeapView(key, value, directCall, reviverConfig) {
		            if (!directCall && value && typeof value === 'object' && SpawnJSInterop._in('_heapViewInfo', value)) {
		                // auto-reattach if needed
		                // this allows creating a fresh HeapView if needed on `set` and `call` (with the exception of call reattach only working if the view is in teh root args list. no object walking is done)
		                var heapViewInfo = value._heapViewInfo;
		                value = SpawnJSInterop.heapViewRefresh(heapViewInfo);
		            }
		            return value;
		        }
		        // tape revivers (JSTape.WriteRevived) for a Task that completed before it was written
		        static promiseResolved(key, value) { return Promise.resolve(value); }
		        static promiseRejected(key, value) { return Promise.reject(value); }
		        // create a new Promsie with the resolve and reject methods attached to the promise for easy calling from .Net
		        static newEasyPromise() {
		            var _resolve = null;
		            var _reject = null;
		            var promise = new Promise((resolve, reject) => {
		                _resolve = resolve;
		                _reject = reject;
		            });
		            promise.resolve = _resolve;
		            promise.reject = _reject;
		            return promise
		        }
		        // Reviver used by BigIntegerMarshaller: a BigInteger crosses as its decimal string, because a JS
		        // number cannot hold one exactly, and is revived into a real BigInt here.
		        // Revivers are called as (key, value, directCall) by the tape (TagRevive, JSTape.WriteRevived) - a plain
		        // (value) signature would silently revive the PROPERTY NAME instead of the value.
		        static stringToBigInt(key, value) {
		            if (!globalThis.BigInt) throw new Error('BigInt not supported on this platform');
		            return value === undefined || value === null ? null : globalThis.BigInt(value);
		        }
		        // object constructor names
		        // returns string[]
		        static getConstructorNames(obj) {
		            var constructorNames = [];
		            if (obj === void 0 || obj === null) return constructorNames;
		            var o = obj;
		            var cName;
		            while (1) {
		                o = Object.getPrototypeOf(o);
		                cName = o?.constructor?.name;
		                if (!cName) break;
		                if (constructorNames.indexOf(cName) !== -1) continue;
		                constructorNames.push(cName);
		            }
		            return constructorNames;
		        }
		        // returns string[] of the target's property names.
		        // hasOwnProperty true restricts to the object's own enumerable keys (Object.keys); false walks the
		        // prototype chain too, which is what you need to enumerate a DOM object's API rather than just the
		        // handful of own properties it happens to carry.
		        static objectKeys(target, hasOwnProperty) {
		            if (target === void 0 || target === null) return [];
		            if (hasOwnProperty) return Object.keys(target);
		            var keys = [];
		            for (var key in target) {
		                if (keys.indexOf(key) === -1) keys.push(key);
		            }
		            return keys;
		        }
		        // Pipe the value through each reviver sequentially; a reviver that drops the value (undefined) skips the rest.
		        // A plain loop: this runs for every argument of every call, and reduce() allocated a closure each time.
		        static reviveValue(key, value, directCall) {
		            var revivers = SpawnJSInterop._revivers;
		            for (var i = 0; i < revivers.length && value !== undefined; i++) {
		                value = revivers[i](key, value, directCall); // directCall tells the reviver this is a call revive as opposed to a propertySet revive
		            }
		            return value;
		        }
		        static replaceValue(key, value, directCall) {
		            var replacers = SpawnJSInterop._replacers;
		            for (var i = 0; i < replacers.length && value !== undefined; i++) {
		                value = replacers[i](key, value, directCall);
		            }
		            return value;
		        }
		        // returns the types the object inherits from
		        // returns string[]
		        static getPropertyConstructorNames(parent, key) {
		            return SpawnJSInterop.getConstructorNames(parent[key]);
		        }
		        // converts to an error string or returns a generic error string.
		        // A NAMED error (Error subclasses, DOMException - NotFoundError, NotAllowedError, AbortError ... -
		        // and OverconstrainedError, which often has an EMPTY message) is sent as
		        // "\u0001" + name + "\u0002" + message so .Net can rebuild a JSException with its Name
		        // (JSException.FromInteropError). Only the message used to be sent: the name was lost, and an
		        // empty-message OverconstrainedError from getUserMedia arrived as a blank exception.
		        static errorToString(error) {
		            if (!error) return "Unknown error";
		            if (typeof error === 'string') return error;
		            let name = null;
		            let message = null;
		            if (typeof error === 'object') {
		                try { if (typeof error.name === 'string' && error.name) name = error.name; } catch { }
		                try { if (typeof error.message === 'string') message = error.message; } catch { }
		                if (message === null && !(error instanceof Error)) {
		                    try { message = JSON.stringify(error); } catch { message = String(error); }
		                }
		                // OverconstrainedError reports the failing constraint separately
		                try { if (typeof error.constraint === 'string' && error.constraint) message = (message ? message + ' ' : '') + '(constraint: ' + error.constraint + ')'; } catch { }
		            }
		            else {
		                message = String(error);
		            }
		            if (!message) message = name ? '' : 'Unknown error';
		            return name ? '\u0001' + name + '\u0002' + message : message;
		        }
		        // Main .Net to JS entrypoint
		        static async _spawnJSInteropLoadExportsAsync(dotnetId, assemblyName) {
		            var dotnet = SpawnJSInterop.spawnJSObjectGet(dotnetId);
		            var assemblyExports = await dotnet.getAssemblyExports(assemblyName);
		            var spawnJSExports = assemblyName.split('.').reduce((acc, key) => acc[key], assemblyExports);
		            dotnet.spawnJSExports = spawnJSExports;
		        }
		        // prepares the variable for .Net based on returnType
		        static _serializeToNet(returnType, ret) {
		            switch (returnType) {
		                case 0:  // void
		                    return;
		                case 6:  // SpawnJSObject - Number
		                case 7:  // SpawnJSObjectNonNullable - Number
		                    return SpawnJSInterop.spawnJSObjectHold(ret);
		                case 8:  // Json
		                    return JSON.stringify(ret);
		                case 1:  // Double
		                case 2:  // Boolean
		                case 3:  // DoubleNullable
		                case 4:  // BooleanNullable
		                case 9:  // Int32
		                case 10: // Int32Nullable
		                    return ret;
		                case 5:  // String
		                    if (ret && typeof ret !== 'string') {
		                        ret = Object(ret).toString();
		                    }
		                    return ret;
		            }
		            // the default is to return as is
		            return ret;
		        }
		        static wasmMemoryBuffer(dotnet) {
		            var found = SpawnJSInterop.#findWasmMemory(dotnet);
		            if (!found) throw new Error('SpawnJSInterop: could not reach the WebAssembly memory buffer');
		            return found.buffer;
		        }
		        // returns the name of the path the memory buffer was found under, or '' if it was not found
		        static wasmMemoryBufferSource(dotnet) {
		            var found = SpawnJSInterop.#findWasmMemory(dotnet);
		            return found ? found.source : '';
		        }
		        static #findWasmMemory(dotnet) {
		            var rt = dotnet;
		            if (!rt) return null;
		            var candidates = [
		                ['Module.HEAPU8.buffer', () => rt.Module?.HEAPU8?.buffer],
		                ['Module.wasmMemory.buffer', () => rt.Module?.wasmMemory?.buffer],
		                ['localHeapViewU8().buffer', () => rt.localHeapViewU8?.()?.buffer],
		                ['getHeapU8().buffer', () => rt.getHeapU8?.()?.buffer],
		            ];
		            for (var i = 0; i < candidates.length; i++) {
		                var buffer;
		                try { buffer = candidates[i][1](); } catch (ex) { continue; }
		                if (buffer && typeof buffer.byteLength === 'number' && buffer.byteLength > 0) {
		                    return { buffer: buffer, source: candidates[i][0] };
		                }
		            }
		            return null;
		        }
		        // safely checks for a property existence
		        // safely means will not throw, which is needed as simply checking for a
		        // a proeprty can throw an exception (notably on cross-origin windows)
		        static _in(key, obj) {
		            if (obj === null || obj === void 0) return false;
		            try {
		                return key in Object(obj);
		            } catch { }
		            return false;
		        }
		        // returns the path info based on a base object and a property path: `window?.location.href`
		        static pathObjectInfo(rootObject, path) {
		            if (rootObject === null || rootObject === void 0) {
		                // callers must call with the globalThis if they wish to use it as the rootObject.
		                throw new Error('spawnJSInterop.pathObjectInfo error: rootObject cannot be null');
		            }
		            var parent = rootObject;
		            var target;
		            var propertyName;
		            var shortCircuit = false;
		            if (typeof path === 'string' && !(SpawnJSInterop._in(path, parent))) {
		                var parts = path.split('.');
		                propertyName = parts[parts.length - 1];
		                var part;
		                for (var i = 0; i < parts.length - 1; i++) {
		                    part = parts[i];
		                    if (part[part.length - 1] === '?') {
		                        // ? null conditonal found
		                        // if parent does not exist allow undefined/null parent instead of throwing exception
		                        part = part.substring(0, part.length - 1);
		                        parent = parent[part];
		                        if (parent === void 0 || parent === null) {
		                            shortCircuit = true;
		                            break;
		                        }
		                    }
		                    else {
		                        parent = parent[part];
		                    }
		                }
		                if (!shortCircuit) {
		                    target = parent[propertyName];
		                }
		            }
		            else {
		                propertyName = path;
		                target = parent[propertyName];
		            }
		            return {
		                shortCircuit,   // bool - true if the pathfinding short circuited due to a null-conditional
		                parent,         // any - only null or undefined if short circuited due to a null-conditional
		                propertyName,   // any
		                target,         // any
		            };
		        }

		        // The URL this app was LOADED from - the origin of its own main.* / _framework, NOT the host
		        // page's document.baseURI. Under a CDN load the page and the app live at different URLs, and every
		        // worker entry (main.classic.js / main.module.js / _framework/*) must resolve against the APP's
		        // origin. document.baseURI is a page-coupled Blazor-ism that hands back the page root instead.
		        //
		        // Derived per-runtime from THIS app's OWN dotnetRuntime, so two SpawnJS apps loaded from different
		        // origins on one page each get their own base - a module-scope import.meta.url could not, because
		        // the class-definition guard means app B's lib.module.js body never re-runs.
		        //
		        // Fail-loud multi-candidate, the same shape as #findWasmMemory: the runtime exposes its origin
		        // under different shapes across scopes/versions, so every known shape is tried and the one that
		        // worked is reportable via appBaseUriSource(). Returns '' if none resolve, so the caller can fall
		        // back rather than silently build worker URLs against a wrong base.
		        static appBaseUri(dotnet) {
		            var found = this.#findAppBaseUri(dotnet);
		            return found ? found.uri : '';
		        }
		        // Which candidate produced appBaseUri(), or '' - diagnostic, mirrors wasmMemoryBufferSource().
		        static appBaseUriSource(dotnet) {
		            var found = this.#findAppBaseUri(dotnet);
		            return found ? found.source : '';
		        }
		        static import(src) {
		            return import(src);
		        }
		        // The app-root normalizer, exposed so it is diagnosable and testable directly. The test suite
		        // drives THIS function rather than a copy of the logic, so the production path is what is covered.
		        static appRootFromLoadUrl(raw) {
		            return this.#appRootFromLoadUrl(raw);
		        }
		        // Normalizes a URL some runtime artifact was loaded from into the app root, with a trailing slash.
		        //
		        // Every boot artifact - the runtime entry (dotnet.js / dotnet.<fingerprint>.js) and every resource
		        // in the boot manifest (.wasm/.dll assemblies, ICU .dat/.blat, .pdb symbols) - lives in the app's
		        // framework folder, so the app root is that folder's PARENT. Anything else was loaded from the app
		        // root itself: a bundled entrypoint (main.classic.js / main.module.js) sits beside index.html, and
		        // that is what SpawnDev.SpawnJS.WebWorkers bundles before 2.1.9 reported here.
		        //
		        // The framework folder is identified by WHAT was loaded, never by what the folder is NAMED. It is
		        // "_framework" in a normal publish, but a published app may rename it - WebWorkers'
		        // SpawnJSWebWorkersFrameworkFolderName does exactly that, because a browser extension may not have
		        // a root folder starting with '_'. Matching the literal name returned the framework folder itself
		        // as the app root there, and every URL built on it (worker entrypoints above all) resolved one
		        // level too deep.
		        static #appRootFromLoadUrl(raw) {
		            if (typeof raw !== 'string' || raw.length === 0) return '';
		            if (raw.startsWith('blob:')) return '';
		            var url;
		            // `self` is not declared at all under Node (a .NET WebAssembly console app), and `?.` does not guard an
		            // undeclared name: read the page/worker location only where one exists.
		            var base = typeof self !== 'undefined' ? self.location?.href : undefined;
		            try { url = new URL(raw, base); } catch (ex) { return ''; }
		            var segments = url.pathname.split('/');   // leading '' from the root slash
		            var file = segments.pop();                // '' when the url already names a directory
		            // A boot artifact is one level below the app root, whatever its folder is called. Guarded on
		            // length so an artifact served from the origin root cannot walk above it.
		            if (file && this.#isBootArtifact(file) && segments.length > 1) segments.pop();
		            // Resolved against the url itself, not built from url.origin: a file: url (Node loads the app from disk) has
		            // the origin "null". For http(s) this is the same string as origin + path (query and fragment dropped).
		            return new URL(segments.join('/') + '/', url).href;
		        }
		        // True for the runtime entry and for boot-manifest resources - the files that only ever live in
		        // the app's framework folder. Deliberately does NOT match a bundled entrypoint (main.*.js), which
		        // sits at the app root.
		        static #isBootArtifact(fileName) {
		            return /^dotnet(\..+)?\.m?js$/i.test(fileName)
		                || /\.(wasm|dll|dat|blat|pdb)$/i.test(fileName);
		        }
		        static #findAppBaseUri(dotnet) {
		            if (!dotnet) return null;
		            var candidates = [
		                // PROVEN primary (measured across scopes): dotnet.js's own module URL, i.e.
		                // appRoot/_framework/dotnet.<fp>.js - itself import.meta-derived, so it is the real CDN
		                // origin under a CDN load, not the host page. Can be a blob: URL in some worker configs,
		                // which #appRootFromLoadUrl rejects so the resolver falls through to the next candidate.
		                ['Module.mainScriptUrlOrBlob', () => dotnet.Module?.mainScriptUrlOrBlob],
		                // Robust backup: every boot resource carries an absolute resolvedUrl (appRoot/_framework/*),
		                // always populated even when mainScriptUrlOrBlob is a blob.
		                ['getConfig().resources.assembly[0].resolvedUrl', () => dotnet.getConfig?.()?.resources?.assembly?.[0]?.resolvedUrl],
		            ];
		            for (var i = 0; i < candidates.length; i++) {
		                var raw;
		                try { raw = candidates[i][1](); } catch (ex) { continue; }
		                var uri = this.#appRootFromLoadUrl(raw);
		                if (uri) return { uri: uri, source: candidates[i][0] };
		            }
		            return null;
		        }
		    }
		    globalThis.SpawnJSInterop = SpawnJSInterop;
		})();
		return SpawnDev_SpawnJS_kamlhbo8li_lib_module$1;
	}

	var SpawnDev_SpawnJS_kamlhbo8li_lib_moduleExports = requireSpawnDev_SpawnJS_kamlhbo8li_lib_module();
	var SpawnDev_SpawnJS_kamlhbo8li_lib_module = /*@__PURE__*/getDefaultExportFromCjs(SpawnDev_SpawnJS_kamlhbo8li_lib_moduleExports);

	var ___2F_SpawnDev_SpawnJS_kamlhbo8li_lib_module_js = /*#__PURE__*/_mergeNamespaces({
		__proto__: null,
		default: SpawnDev_SpawnJS_kamlhbo8li_lib_module
	}, [SpawnDev_SpawnJS_kamlhbo8li_lib_moduleExports]);

	//! Licensed to the .NET Foundation under one or more agreements.
	//! The .NET Foundation licenses this file to you under the MIT license.
	var e=false;const t=async()=>WebAssembly.validate(new Uint8Array([0,97,115,109,1,0,0,0,1,4,1,96,0,0,3,2,1,0,10,8,1,6,0,6,64,25,11,11])),o=async()=>WebAssembly.validate(new Uint8Array([0,97,115,109,1,0,0,0,1,5,1,96,0,1,123,3,2,1,0,10,15,1,13,0,65,1,253,15,65,2,253,15,253,128,2,11])),n=async()=>WebAssembly.validate(new Uint8Array([0,97,115,109,1,0,0,0,1,5,1,96,0,1,123,3,2,1,0,10,10,1,8,0,65,0,253,15,253,98,11])),r=Symbol.for("wasm promise_control");function i(e,t){let o=null;const n=new Promise((function(n,r){o={isDone:false,promise:null,resolve:t=>{o.isDone||(o.isDone=true,n(t),e&&e());},reject:e=>{o.isDone||(o.isDone=true,r(e),t&&t());}};}));o.promise=n;const i=n;return i[r]=o,{promise:i,promise_control:o}}function s(e){return e[r]}function a(e){e&&function(e){return void 0!==e[r]}(e)||Be(false,"Promise is not controllable");}const l="__mono_message__",c=["debug","log","trace","warn","info","error"],d="MONO_WASM: ";let u,f,m,g,p,h;function w(e){g=e;}function b(e){if(Pe.diagnosticTracing){const t="function"==typeof e?e():e;console.debug(d+t);}}function y(e,...t){console.info(d+e,...t);}function v(e,...t){console.info(e,...t);}function E(e,...t){console.warn(d+e,...t);}function _(e,...t){if(t&&t.length>0&&t[0]&&"object"==typeof t[0]){if(t[0].silent)return;if(t[0].toString)return void console.error(d+e,t[0].toString())}console.error(d+e,...t);}function x(e,t,o){return function(...n){try{let r=n[0];if(void 0===r)r="undefined";else if(null===r)r="null";else if("function"==typeof r)r=r.toString();else if("string"!=typeof r)try{r=JSON.stringify(r);}catch(e){r=r.toString();}t(o?JSON.stringify({method:e,payload:r,arguments:n.slice(1)}):[e+r,...n.slice(1)]);}catch(e){m.error(`proxyConsole failed: ${e}`);}}}function j(e,t,o){f=t,g=e,m={...t};const n=`${o}/console`.replace("https://","wss://").replace("http://","ws://");u=new WebSocket(n),u.addEventListener("error",A),u.addEventListener("close",S),function(){for(const e of c)f[e]=x(`console.${e}`,T,true);}();}function R(e){let t=30;const o=()=>{u?0==u.bufferedAmount||0==t?(e&&v(e),function(){for(const e of c)f[e]=x(`console.${e}`,m.log,false);}(),u.removeEventListener("error",A),u.removeEventListener("close",S),u.close(1e3,e),u=void 0):(t--,globalThis.setTimeout(o,100)):e&&m&&m.log(e);};o();}function T(e){u&&u.readyState===WebSocket.OPEN?u.send(e):m.log(e);}function A(e){m.error(`[${g}] proxy console websocket error: ${e}`,e);}function S(e){m.debug(`[${g}] proxy console websocket closed: ${e}`,e);}function D(){Pe.preferredIcuAsset=O(Pe.config);let e="invariant"==Pe.config.globalizationMode;if(!e)if(Pe.preferredIcuAsset)Pe.diagnosticTracing&&b("ICU data archive(s) available, disabling invariant mode");else {if("custom"===Pe.config.globalizationMode||"all"===Pe.config.globalizationMode||"sharded"===Pe.config.globalizationMode){const e="invariant globalization mode is inactive and no ICU data archives are available";throw _(`ERROR: ${e}`),new Error(e)}Pe.diagnosticTracing&&b("ICU data archive(s) not available, using invariant globalization mode"),e=true,Pe.preferredIcuAsset=null;}const t="DOTNET_SYSTEM_GLOBALIZATION_INVARIANT",o=Pe.config.environmentVariables;if(void 0===o[t]&&e&&(o[t]="1"),void 0===o.TZ)try{const e=Intl.DateTimeFormat().resolvedOptions().timeZone||null;e&&(o.TZ=e);}catch(e){y("failed to detect timezone, will fallback to UTC");}}function O(e){var t;if((null===(t=e.resources)||void 0===t?void 0:t.icu)&&"invariant"!=e.globalizationMode){const t=e.applicationCulture||(ke?globalThis.navigator&&globalThis.navigator.languages&&globalThis.navigator.languages[0]:Intl.DateTimeFormat().resolvedOptions().locale),o=e.resources.icu;let n=null;if("custom"===e.globalizationMode){if(o.length>=1)return o[0].name}else t&&"all"!==e.globalizationMode?"sharded"===e.globalizationMode&&(n=function(e){const t=e.split("-")[0];return "en"===t||["fr","fr-FR","it","it-IT","de","de-DE","es","es-ES"].includes(e)?"icudt_EFIGS.dat":["zh","ko","ja"].includes(t)?"icudt_CJK.dat":"icudt_no_CJK.dat"}(t)):n="icudt.dat";if(n)for(let e=0;e<o.length;e++){const t=o[e];if(t.virtualPath===n)return t.name}}return e.globalizationMode="invariant",null}(new Date).valueOf();const C=class{constructor(e){this.url=e;}toString(){return this.url}};async function k(e,t){try{const o="function"==typeof globalThis.fetch;if(Se){const n=e.startsWith("file://");if(!n&&o)return globalThis.fetch(e,t||{credentials:"same-origin"});p||(h=Ne.require("url"),p=Ne.require("fs")),n&&(e=h.fileURLToPath(e));const r=await p.promises.readFile(e);return {ok:!0,headers:{length:0,get:()=>null},url:e,arrayBuffer:()=>r,json:()=>JSON.parse(r),text:()=>{throw new Error("NotImplementedException")}}}if(o)return globalThis.fetch(e,t||{credentials:"same-origin"});if("function"==typeof read)return {ok:!0,url:e,headers:{length:0,get:()=>null},arrayBuffer:()=>new Uint8Array(read(e,"binary")),json:()=>JSON.parse(read(e,"utf8")),text:()=>read(e,"utf8")}}catch(t){return {ok:false,url:e,status:500,headers:{length:0,get:()=>null},statusText:"ERR28: "+t,arrayBuffer:()=>{throw t},json:()=>{throw t},text:()=>{throw t}}}throw new Error("No fetch implementation available")}function I(e){return "string"!=typeof e&&Be(false,"url must be a string"),!M(e)&&0!==e.indexOf("./")&&0!==e.indexOf("../")&&globalThis.URL&&globalThis.document&&globalThis.document.baseURI&&(e=new URL(e,globalThis.document.baseURI).toString()),e}const U=/^[a-zA-Z][a-zA-Z\d+\-.]*?:\/\//,P=/[a-zA-Z]:[\\/]/;function M(e){return Se||Ie?e.startsWith("/")||e.startsWith("\\")||-1!==e.indexOf("///")||P.test(e):U.test(e)}let L,N=0;const $=[],z=[],W=new Map,F={"js-module-threads":true,"js-module-runtime":true,"js-module-dotnet":true,"js-module-native":true,"js-module-diagnostics":true},B={...F,"js-module-library-initializer":true},V={...F,dotnetwasm:true,heap:true,manifest:true},q={...B,manifest:true},H={...B,dotnetwasm:true},J={dotnetwasm:true,symbols:true},Z={...B,dotnetwasm:true,symbols:true},Q={symbols:true};function G(e){return !("icu"==e.behavior&&e.name!=Pe.preferredIcuAsset)}function K(e,t,o){null!=t||(t=[]),Be(1==t.length,`Expect to have one ${o} asset in resources`);const n=t[0];return n.behavior=o,X(n),e.push(n),n}function X(e){V[e.behavior]&&W.set(e.behavior,e);}function Y(e){Be(V[e],`Unknown single asset behavior ${e}`);const t=W.get(e);if(t&&!t.resolvedUrl)if(t.resolvedUrl=Pe.locateFile(t.name),F[t.behavior]){const e=ge(t);e?("string"!=typeof e&&Be(false,"loadBootResource response for 'dotnetjs' type should be a URL string"),t.resolvedUrl=e):t.resolvedUrl=ce(t.resolvedUrl,t.behavior);}else if("dotnetwasm"!==t.behavior)throw new Error(`Unknown single asset behavior ${e}`);return t}function ee(e){const t=Y(e);return Be(t,`Single asset for ${e} not found`),t}let te=false;async function oe(){if(!te){te=true,Pe.diagnosticTracing&&b("mono_download_assets");try{const e=[],t=[],o=(e,t)=>{!Z[e.behavior]&&G(e)&&Pe.expected_instantiated_assets_count++,!H[e.behavior]&&G(e)&&(Pe.expected_downloaded_assets_count++,t.push(se(e)));};for(const t of $)o(t,e);for(const e of z)o(e,t);Pe.allDownloadsQueued.promise_control.resolve(),Promise.all([...e,...t]).then((()=>{Pe.allDownloadsFinished.promise_control.resolve();})).catch((e=>{throw Pe.err("Error in mono_download_assets: "+e),Xe(1,e),e})),await Pe.runtimeModuleLoaded.promise;const n=async e=>{const t=await e;if(t.buffer){if(!Z[t.behavior]){t.buffer&&"object"==typeof t.buffer||Be(!1,"asset buffer must be array-like or buffer-like or promise of these"),"string"!=typeof t.resolvedUrl&&Be(!1,"resolvedUrl must be string");const e=t.resolvedUrl,o=await t.buffer,n=new Uint8Array(o);pe(t),await Ue.beforeOnRuntimeInitialized.promise,Ue.instantiate_asset(t,e,n);}}else J[t.behavior]?("symbols"===t.behavior&&(await Ue.instantiate_symbols_asset(t),pe(t)),J[t.behavior]&&++Pe.actual_downloaded_assets_count):(t.isOptional||Be(!1,"Expected asset to have the downloaded buffer"),!H[t.behavior]&&G(t)&&Pe.expected_downloaded_assets_count--,!Z[t.behavior]&&G(t)&&Pe.expected_instantiated_assets_count--);},r=[],i=[];for(const t of e)r.push(n(t));for(const e of t)i.push(n(e));Promise.all(r).then((()=>{Ce||Ue.coreAssetsInMemory.promise_control.resolve();})).catch((e=>{throw Pe.err("Error in mono_download_assets: "+e),Xe(1,e),e})),Promise.all(i).then((async()=>{Ce||(await Ue.coreAssetsInMemory.promise,Ue.allAssetsInMemory.promise_control.resolve());})).catch((e=>{throw Pe.err("Error in mono_download_assets: "+e),Xe(1,e),e}));}catch(e){throw Pe.err("Error in mono_download_assets: "+e),e}}}let ne=false;function re(){if(ne)return;ne=true;const e=Pe.config,t=[];if(e.assets)for(const t of e.assets)"object"!=typeof t&&Be(false,`asset must be object, it was ${typeof t} : ${t}`),"string"!=typeof t.behavior&&Be(false,"asset behavior must be known string"),"string"!=typeof t.name&&Be(false,"asset name must be string"),t.resolvedUrl&&"string"!=typeof t.resolvedUrl&&Be(false,"asset resolvedUrl could be string"),t.hash&&"string"!=typeof t.hash&&Be(false,"asset resolvedUrl could be string"),t.pendingDownload&&"object"!=typeof t.pendingDownload&&Be(false,"asset pendingDownload could be object"),t.isCore?$.push(t):z.push(t),X(t);else if(e.resources){const o=e.resources;o.wasmNative||Be(false,"resources.wasmNative must be defined"),o.jsModuleNative||Be(false,"resources.jsModuleNative must be defined"),o.jsModuleRuntime||Be(false,"resources.jsModuleRuntime must be defined"),K(z,o.wasmNative,"dotnetwasm"),K(t,o.jsModuleNative,"js-module-native"),K(t,o.jsModuleRuntime,"js-module-runtime"),o.jsModuleDiagnostics&&K(t,o.jsModuleDiagnostics,"js-module-diagnostics");const n=(e,t,o)=>{const n=e;n.behavior=t,o?(n.isCore=true,$.push(n)):z.push(n);};if(o.coreAssembly)for(let e=0;e<o.coreAssembly.length;e++)n(o.coreAssembly[e],"assembly",true);if(o.assembly)for(let e=0;e<o.assembly.length;e++)n(o.assembly[e],"assembly",!o.coreAssembly);if(0!=e.debugLevel&&Pe.isDebuggingSupported()){if(o.corePdb)for(let e=0;e<o.corePdb.length;e++)n(o.corePdb[e],"pdb",true);if(o.pdb)for(let e=0;e<o.pdb.length;e++)n(o.pdb[e],"pdb",!o.corePdb);}if(e.loadAllSatelliteResources&&o.satelliteResources)for(const e in o.satelliteResources)for(let t=0;t<o.satelliteResources[e].length;t++){const r=o.satelliteResources[e][t];r.culture=e,n(r,"resource",!o.coreAssembly);}if(o.coreVfs)for(let e=0;e<o.coreVfs.length;e++)n(o.coreVfs[e],"vfs",true);if(o.vfs)for(let e=0;e<o.vfs.length;e++)n(o.vfs[e],"vfs",!o.coreVfs);const r=O(e);if(r&&o.icu)for(let e=0;e<o.icu.length;e++){const t=o.icu[e];t.name===r&&n(t,"icu",false);}if(o.wasmSymbols)for(let e=0;e<o.wasmSymbols.length;e++)n(o.wasmSymbols[e],"symbols",false);}if(e.appsettings)for(let t=0;t<e.appsettings.length;t++){const o=e.appsettings[t],n=he(o);"appsettings.json"!==n&&n!==`appsettings.${e.applicationEnvironment}.json`||z.push({name:o,behavior:"vfs",cache:"no-cache",useCredentials:true});}e.assets=[...$,...z,...t];}async function ie(e){const t=await se(e);return await t.pendingDownloadInternal.response,t.buffer}async function se(e){try{return await ae(e)}catch(t){if(!Pe.enableDownloadRetry)throw t;if(Ie||Se)throw t;if(e.pendingDownload&&e.pendingDownloadInternal==e.pendingDownload)throw t;if(e.resolvedUrl&&-1!=e.resolvedUrl.indexOf("file://"))throw t;if(t&&404==t.status)throw t;e.pendingDownloadInternal=void 0,await Pe.allDownloadsQueued.promise;try{return Pe.diagnosticTracing&&b(`Retrying download '${e.name}'`),await ae(e)}catch(t){return e.pendingDownloadInternal=void 0,await new Promise((e=>globalThis.setTimeout(e,100))),Pe.diagnosticTracing&&b(`Retrying download (2) '${e.name}' after delay`),await ae(e)}}}async function ae(e){for(;L;)await L.promise;try{++N,N==Pe.maxParallelDownloads&&(Pe.diagnosticTracing&&b("Throttling further parallel downloads"),L=i());const t=await async function(e){if(e.pendingDownload&&(e.pendingDownloadInternal=e.pendingDownload),e.pendingDownloadInternal&&e.pendingDownloadInternal.response)return e.pendingDownloadInternal.response;if(e.buffer){const t=await e.buffer;return e.resolvedUrl||(e.resolvedUrl="undefined://"+e.name),e.pendingDownloadInternal={url:e.resolvedUrl,name:e.name,response:Promise.resolve({ok:!0,arrayBuffer:()=>t,json:()=>JSON.parse(new TextDecoder("utf-8").decode(t)),text:()=>{throw new Error("NotImplementedException")},headers:{get:()=>{}}})},e.pendingDownloadInternal.response}const t=e.loadRemote&&Pe.config.remoteSources?Pe.config.remoteSources:[""];let o;for(let n of t){n=n.trim(),"./"===n&&(n="");const t=le(e,n);e.name===t?Pe.diagnosticTracing&&b(`Attempting to download '${t}'`):Pe.diagnosticTracing&&b(`Attempting to download '${t}' for ${e.name}`);try{e.resolvedUrl=t;const n=fe(e);if(e.pendingDownloadInternal=n,o=await n.response,!o||!o.ok)continue;return o}catch(e){o||(o={ok:!1,url:t,status:0,statusText:""+e});continue}}const n=e.isOptional||e.name.match(/\.pdb$/)&&Pe.config.ignorePdbLoadErrors;if(o||Be(!1,`Response undefined ${e.name}`),!n){const t=new Error(`download '${o.url}' for ${e.name} failed ${o.status} ${o.statusText}`);throw t.status=o.status,t}y(`optional download '${o.url}' for ${e.name} failed ${o.status} ${o.statusText}`);}(e);return t?(J[e.behavior]||(e.buffer=await t.arrayBuffer(),++Pe.actual_downloaded_assets_count),e):e}finally{if(--N,L&&N==Pe.maxParallelDownloads-1){Pe.diagnosticTracing&&b("Resuming more parallel downloads");const e=L;L=void 0,e.promise_control.resolve();}}}function le(e,t){let o;return null==t&&Be(false,`sourcePrefix must be provided for ${e.name}`),e.resolvedUrl?o=e.resolvedUrl:(o=""===t?"assembly"===e.behavior||"pdb"===e.behavior?e.name:"resource"===e.behavior&&e.culture&&""!==e.culture?`${e.culture}/${e.name}`:e.name:t+e.name,o=ce(Pe.locateFile(o),e.behavior)),o&&"string"==typeof o||Be(false,"attemptUrl need to be path or url string"),o}function ce(e,t){return Pe.modulesUniqueQuery&&q[t]&&(e+=Pe.modulesUniqueQuery),e}let de=0;const ue=new Set;function fe(e){try{e.resolvedUrl||Be(!1,"Request's resolvedUrl must be set");const t=function(e){let t=e.resolvedUrl;if(Pe.loadBootResource){const o=ge(e);if(o instanceof Promise)return o;"string"==typeof o&&(t=o);}const o={};return e.cache?o.cache=e.cache:Pe.config.disableNoCacheFetch||(o.cache="no-cache"),e.useCredentials?o.credentials="include":!Pe.config.disableIntegrityCheck&&e.hash&&(o.integrity=e.hash),Pe.fetch_like(t,o)}(e),o={name:e.name,url:e.resolvedUrl,response:t};return ue.add(e.name),o.response.then((()=>{"assembly"==e.behavior&&Pe.loadedAssemblies.push(e.name),de++,Pe.onDownloadResourceProgress&&Pe.onDownloadResourceProgress(de,ue.size);})),o}catch(t){const o={ok:false,url:e.resolvedUrl,status:500,statusText:"ERR29: "+t,arrayBuffer:()=>{throw t},json:()=>{throw t}};return {name:e.name,url:e.resolvedUrl,response:Promise.resolve(o)}}}const me={resource:"assembly",assembly:"assembly",pdb:"pdb",icu:"globalization",vfs:"configuration",manifest:"manifest",dotnetwasm:"dotnetwasm","js-module-dotnet":"dotnetjs","js-module-native":"dotnetjs","js-module-runtime":"dotnetjs","js-module-threads":"dotnetjs"};function ge(e){var t;if(Pe.loadBootResource){const o=null!==(t=e.hash)&&void 0!==t?t:"",n=e.resolvedUrl,r=me[e.behavior];if(r){const t=Pe.loadBootResource(r,e.name,n,o,e.behavior);return "string"==typeof t?I(t):t}}}function pe(e){e.pendingDownloadInternal=null,e.pendingDownload=null,e.buffer=null,e.moduleExports=null;}function he(e){let t=e.lastIndexOf("/");return t>=0&&t++,e.substring(t)}async function we(e){e&&await Promise.all((null!=e?e:[]).map((e=>async function(e){try{const t=e.name;if(!e.moduleExports){const o=ce(Pe.locateFile(t),"js-module-library-initializer");Pe.diagnosticTracing&&b(`Attempting to import '${o}' for ${e}`),e.moduleExports=await import(((s) => typeof s === "string" && s[0] === "." && (s[1] === "/" || (s[1] === "." && s[2] === "/")) ? new URL(s, new URL("_framework/", __spawnjsBundleUrl).href).href : s)(/*! webpackIgnore: true */o));}Pe.libraryInitializers.push({scriptName:t,exports:e.moduleExports});}catch(t){E(`Failed to import library initializer '${e}': ${t}`);}}(e))));}async function be(e,t){if(!Pe.libraryInitializers)return;const o=[];for(let n=0;n<Pe.libraryInitializers.length;n++){const r=Pe.libraryInitializers[n];r.exports[e]&&o.push(ye(r.scriptName,e,(()=>r.exports[e](...t))));}await Promise.all(o);}async function ye(e,t,o){try{await o();}catch(o){throw E(`Failed to invoke '${t}' on library initializer '${e}': ${o}`),Xe(1,o),o}}function ve(e,t){if(e===t)return e;const o={...t};return void 0!==o.assets&&o.assets!==e.assets&&(o.assets=[...e.assets||[],...o.assets||[]]),void 0!==o.resources&&(o.resources=_e(e.resources||{assembly:[],jsModuleNative:[],jsModuleRuntime:[],wasmNative:[]},o.resources)),void 0!==o.environmentVariables&&(o.environmentVariables={...e.environmentVariables||{},...o.environmentVariables||{}}),void 0!==o.runtimeOptions&&o.runtimeOptions!==e.runtimeOptions&&(o.runtimeOptions=[...e.runtimeOptions||[],...o.runtimeOptions||[]]),Object.assign(e,o)}function Ee(e,t){if(e===t)return e;const o={...t};return o.config&&(e.config||(e.config={}),o.config=ve(e.config,o.config)),Object.assign(e,o)}function _e(e,t){if(e===t)return e;const o={...t};return void 0!==o.coreAssembly&&(o.coreAssembly=[...e.coreAssembly||[],...o.coreAssembly||[]]),void 0!==o.assembly&&(o.assembly=[...e.assembly||[],...o.assembly||[]]),void 0!==o.lazyAssembly&&(o.lazyAssembly=[...e.lazyAssembly||[],...o.lazyAssembly||[]]),void 0!==o.corePdb&&(o.corePdb=[...e.corePdb||[],...o.corePdb||[]]),void 0!==o.pdb&&(o.pdb=[...e.pdb||[],...o.pdb||[]]),void 0!==o.jsModuleWorker&&(o.jsModuleWorker=[...e.jsModuleWorker||[],...o.jsModuleWorker||[]]),void 0!==o.jsModuleNative&&(o.jsModuleNative=[...e.jsModuleNative||[],...o.jsModuleNative||[]]),void 0!==o.jsModuleDiagnostics&&(o.jsModuleDiagnostics=[...e.jsModuleDiagnostics||[],...o.jsModuleDiagnostics||[]]),void 0!==o.jsModuleRuntime&&(o.jsModuleRuntime=[...e.jsModuleRuntime||[],...o.jsModuleRuntime||[]]),void 0!==o.wasmSymbols&&(o.wasmSymbols=[...e.wasmSymbols||[],...o.wasmSymbols||[]]),void 0!==o.wasmNative&&(o.wasmNative=[...e.wasmNative||[],...o.wasmNative||[]]),void 0!==o.icu&&(o.icu=[...e.icu||[],...o.icu||[]]),void 0!==o.satelliteResources&&(o.satelliteResources=function(e,t){if(e===t)return e;for(const o in t)e[o]=[...e[o]||[],...t[o]||[]];return e}(e.satelliteResources||{},o.satelliteResources||{})),void 0!==o.modulesAfterConfigLoaded&&(o.modulesAfterConfigLoaded=[...e.modulesAfterConfigLoaded||[],...o.modulesAfterConfigLoaded||[]]),void 0!==o.modulesAfterRuntimeReady&&(o.modulesAfterRuntimeReady=[...e.modulesAfterRuntimeReady||[],...o.modulesAfterRuntimeReady||[]]),void 0!==o.extensions&&(o.extensions={...e.extensions||{},...o.extensions||{}}),void 0!==o.vfs&&(o.vfs=[...e.vfs||[],...o.vfs||[]]),Object.assign(e,o)}function xe(){const e=Pe.config;if(e.environmentVariables=e.environmentVariables||{},e.runtimeOptions=e.runtimeOptions||[],e.resources=e.resources||{assembly:[],jsModuleNative:[],jsModuleWorker:[],jsModuleRuntime:[],wasmNative:[],vfs:[],satelliteResources:{}},e.assets){Pe.diagnosticTracing&&b("config.assets is deprecated, use config.resources instead");for(const t of e.assets){const o={};switch(t.behavior){case "assembly":o.assembly=[t];break;case "pdb":o.pdb=[t];break;case "resource":o.satelliteResources={},o.satelliteResources[t.culture]=[t];break;case "icu":o.icu=[t];break;case "symbols":o.wasmSymbols=[t];break;case "vfs":o.vfs=[t];break;case "dotnetwasm":o.wasmNative=[t];break;case "js-module-threads":o.jsModuleWorker=[t];break;case "js-module-runtime":o.jsModuleRuntime=[t];break;case "js-module-native":o.jsModuleNative=[t];break;case "js-module-diagnostics":o.jsModuleDiagnostics=[t];break;case "js-module-dotnet":break;default:throw new Error(`Unexpected behavior ${t.behavior} of asset ${t.name}`)}_e(e.resources,o);}}e.debugLevel,e.applicationEnvironment||(e.applicationEnvironment="Production"),e.applicationCulture&&(e.environmentVariables.LANG=`${e.applicationCulture}.UTF-8`),Ue.diagnosticTracing=Pe.diagnosticTracing=!!e.diagnosticTracing,Ue.waitForDebugger=e.waitForDebugger,Pe.maxParallelDownloads=e.maxParallelDownloads||Pe.maxParallelDownloads,Pe.enableDownloadRetry=void 0!==e.enableDownloadRetry?e.enableDownloadRetry:Pe.enableDownloadRetry;}let je=false;async function Re(e){var t;if(je)return void await Pe.afterConfigLoaded.promise;let o;try{if(e.configSrc||Pe.config&&0!==Object.keys(Pe.config).length&&(Pe.config.assets||Pe.config.resources)||(e.configSrc="dotnet.boot.js"),o=e.configSrc,je=!0,o&&(Pe.diagnosticTracing&&b("mono_wasm_load_config"),await async function(e){const t=e.configSrc,o=Pe.locateFile(t);let n=null;void 0!==Pe.loadBootResource&&(n=Pe.loadBootResource("manifest",t,o,"","manifest"));let r,i=null;if(n)if("string"==typeof n)n.includes(".json")?(i=await s(I(n)),r=await Ae(i)):r=(await import(((s) => typeof s === "string" && s[0] === "." && (s[1] === "/" || (s[1] === "." && s[2] === "/")) ? new URL(s, new URL("_framework/", __spawnjsBundleUrl).href).href : s)(I(n)))).config;else {const e=await n;"function"==typeof e.json?(i=e,r=await Ae(i)):r=e.config;}else o.includes(".json")?(i=await s(ce(o,"manifest")),r=await Ae(i)):r=(await import(((s) => typeof s === "string" && s[0] === "." && (s[1] === "/" || (s[1] === "." && s[2] === "/")) ? new URL(s, new URL("_framework/", __spawnjsBundleUrl).href).href : s)(ce(o,"manifest")))).config;function s(e){return Pe.fetch_like(e,{method:"GET",credentials:"include",cache:"no-cache"})}Pe.config.applicationEnvironment&&(r.applicationEnvironment=Pe.config.applicationEnvironment),ve(Pe.config,r);}(e)),xe(),await we(null===(t=Pe.config.resources)||void 0===t?void 0:t.modulesAfterConfigLoaded),await be("onRuntimeConfigLoaded",[Pe.config]),e.onConfigLoaded)try{await e.onConfigLoaded(Pe.config,Le),xe();}catch(e){throw _("onConfigLoaded() failed",e),e}xe(),Pe.afterConfigLoaded.promise_control.resolve(Pe.config);}catch(t){const n=`Failed to load config file ${o} ${t} ${null==t?void 0:t.stack}`;throw Pe.config=e.config=Object.assign(Pe.config,{message:n,error:t,isError:true}),Xe(1,new Error(n)),t}}function Te(){return !!globalThis.navigator&&(Pe.isChromium||Pe.isFirefox)}async function Ae(e){const t=Pe.config,o=await e.json();t.applicationEnvironment||o.applicationEnvironment||(o.applicationEnvironment=e.headers.get("Blazor-Environment")||e.headers.get("DotNet-Environment")||void 0),o.environmentVariables||(o.environmentVariables={});const n=e.headers.get("DOTNET-MODIFIABLE-ASSEMBLIES");n&&(o.environmentVariables.DOTNET_MODIFIABLE_ASSEMBLIES=n);const r=e.headers.get("ASPNETCORE-BROWSER-TOOLS");return r&&(o.environmentVariables.__ASPNETCORE_BROWSER_TOOLS=r),o}"function"!=typeof importScripts||globalThis.onmessage||(globalThis.dotnetSidecar=true);const Se="object"==typeof process&&"object"==typeof process.versions&&"string"==typeof process.versions.node,De="function"==typeof importScripts,Oe=De&&"undefined"!=typeof dotnetSidecar,Ce=De&&!Oe,ke="object"==typeof window||De&&!Se,Ie=!ke&&!Se;let Ue={},Pe={},Me={},Le={},Ne={},$e=false;const ze={},We={config:ze},Fe={mono:{},binding:{},internal:Ne,module:We,loaderHelpers:Pe,runtimeHelpers:Ue,diagnosticHelpers:Me,api:Le};function Be(e,t){if(e)return;const o="Assert failed: "+("function"==typeof t?t():t),n=new Error(o);_(o,n),Ue.nativeAbort(n);}function Ve(){return void 0!==Pe.exitCode}function qe(){return Ue.runtimeReady&&!Ve()}function He(){Ve()&&Be(false,`.NET runtime already exited with ${Pe.exitCode} ${Pe.exitReason}. You can use runtime.runMain() which doesn't exit the runtime.`),Ue.runtimeReady||Be(false,".NET runtime didn't start yet. Please call dotnet.create() first.");}function Je(){ke&&(globalThis.addEventListener("unhandledrejection",et),globalThis.addEventListener("error",tt));}let Ze,Qe;function Ge(e){Qe&&Qe(e),Xe(e,Pe.exitReason);}function Ke(e){Ze&&Ze(e||Pe.exitReason),Xe(1,e||Pe.exitReason);}function Xe(t,o){var n,r;const i=o&&"object"==typeof o;t=i&&"number"==typeof o.status?o.status:void 0===t?-1:t;const s=i&&"string"==typeof o.message?o.message:""+o;(o=i?o:Ue.ExitStatus?function(e,t){const o=new Ue.ExitStatus(e);return o.message=t,o.toString=()=>t,o}(t,s):new Error("Exit with code "+t+" "+s)).status=t,o.message||(o.message=s);const a=""+(o.stack||(new Error).stack);try{Object.defineProperty(o,"stack",{get:()=>a});}catch(e){}const l=!!o.silent;if(o.silent=true,Ve())Pe.diagnosticTracing&&b("mono_exit called after exit");else {try{We.onAbort==Ke&&(We.onAbort=Ze),We.onExit==Ge&&(We.onExit=Qe),ke&&(globalThis.removeEventListener("unhandledrejection",et),globalThis.removeEventListener("error",tt)),Ue.runtimeReady?(Ue.jiterpreter_dump_stats&&Ue.jiterpreter_dump_stats(!1),0===t&&(null===(n=Pe.config)||void 0===n?void 0:n.interopCleanupOnExit)&&Ue.forceDisposeProxies(!0,!0),e&&0!==t&&(null===(r=Pe.config)||void 0===r||r.dumpThreadsOnNonZeroExit)):(Pe.diagnosticTracing&&b(`abort_startup, reason: ${o}`),function(e){Pe.allDownloadsQueued.promise_control.reject(e),Pe.allDownloadsFinished.promise_control.reject(e),Pe.afterConfigLoaded.promise_control.reject(e),Pe.wasmCompilePromise.promise_control.reject(e),Pe.runtimeModuleLoaded.promise_control.reject(e),Ue.dotnetReady&&(Ue.dotnetReady.promise_control.reject(e),Ue.afterInstantiateWasm.promise_control.reject(e),Ue.beforePreInit.promise_control.reject(e),Ue.afterPreInit.promise_control.reject(e),Ue.afterPreRun.promise_control.reject(e),Ue.beforeOnRuntimeInitialized.promise_control.reject(e),Ue.afterOnRuntimeInitialized.promise_control.reject(e),Ue.afterPostRun.promise_control.reject(e));}(o));}catch(e){E("mono_exit A failed",e);}try{l||(function(e,t){if(0!==e&&t){const e=Ue.ExitStatus&&t instanceof Ue.ExitStatus?b:_;"string"==typeof t?e(t):(void 0===t.stack&&(t.stack=(new Error).stack+""),t.message?e(Ue.stringify_as_error_with_stack?Ue.stringify_as_error_with_stack(t.message+"\n"+t.stack):t.message+"\n"+t.stack):e(JSON.stringify(t)));}!Ce&&Pe.config&&(Pe.config.logExitCode?Pe.config.forwardConsoleLogsToWS?R("WASM EXIT "+e):v("WASM EXIT "+e):Pe.config.forwardConsoleLogsToWS&&R());}(t,o),function(e){if(ke&&!Ce&&Pe.config&&Pe.config.appendElementOnExit&&document){const t=document.createElement("label");t.id="tests_done",0!==e&&(t.style.background="red"),t.innerHTML=""+e,document.body.appendChild(t);}}(t));}catch(e){E("mono_exit B failed",e);}Pe.exitCode=t,Pe.exitReason||(Pe.exitReason=o),!Ce&&Ue.runtimeReady&&We.runtimeKeepalivePop();}if(Pe.config&&Pe.config.asyncFlushOnExit&&0===t)throw (async()=>{try{await async function(){try{const e=await import(/*! webpackIgnore: true */'process'),t=e=>new Promise(((t,o)=>{e.on("error",o),e.end("","utf8",t);})),o=t(e.stderr),n=t(e.stdout);let r;const i=new Promise((e=>{r=setTimeout((()=>e("timeout")),1e3);}));await Promise.race([Promise.all([n,o]),i]),clearTimeout(r);}catch(e){_(`flushing std* streams failed: ${e}`);}}();}finally{Ye(t,o);}})(),o;Ye(t,o);}function Ye(e,t){if(Ue.runtimeReady&&Ue.nativeExit)try{Ue.nativeExit(e);}catch(e){!Ue.ExitStatus||e instanceof Ue.ExitStatus||E("set_exit_code_and_quit_now failed: "+e.toString());}if(0!==e||!ke)throw Se&&Ne.process?Ne.process.exit(e):Ue.quit&&Ue.quit(e,t),t}function et(e){ot(e,e.reason,"rejection");}function tt(e){ot(e,e.error,"error");}function ot(e,t,o){e.preventDefault();try{t||(t=new Error("Unhandled "+o)),void 0===t.stack&&(t.stack=(new Error).stack),t.stack=t.stack+"",t.silent||(_("Unhandled error:",t),Xe(1,t));}catch(e){}}!function(e){if($e)throw new Error("Loader module already loaded");$e=true,Ue=e.runtimeHelpers,Pe=e.loaderHelpers,Me=e.diagnosticHelpers,Le=e.api,Ne=e.internal,Object.assign(Le,{INTERNAL:Ne,invokeLibraryInitializers:be}),Object.assign(e.module,{config:ve(ze,{environmentVariables:{}})});const r={mono_wasm_bindings_is_ready:false,config:e.module.config,diagnosticTracing:false,nativeAbort:e=>{throw e||new Error("abort")},nativeExit:e=>{throw new Error("exit:"+e)}},l={gitHash:"70751fcf866e05a69b085a8d9e233b5da81aef80",config:e.module.config,diagnosticTracing:false,maxParallelDownloads:16,enableDownloadRetry:true,_loaded_files:[],loadedFiles:[],loadedAssemblies:[],libraryInitializers:[],workerNextNumber:1,actual_downloaded_assets_count:0,actual_instantiated_assets_count:0,expected_downloaded_assets_count:0,expected_instantiated_assets_count:0,afterConfigLoaded:i(),allDownloadsQueued:i(),allDownloadsFinished:i(),wasmCompilePromise:i(),runtimeModuleLoaded:i(),loadingWorkers:i(),is_exited:Ve,is_runtime_running:qe,assert_runtime_running:He,mono_exit:Xe,createPromiseController:i,getPromiseController:s,assertIsControllablePromise:a,mono_download_assets:oe,resolve_single_asset_path:ee,setup_proxy_console:j,set_thread_prefix:w,installUnhandledErrorHandler:Je,retrieve_asset_download:ie,invokeLibraryInitializers:be,isDebuggingSupported:Te,exceptions:t,simd:n,relaxedSimd:o};Object.assign(Ue,r),Object.assign(Pe,l);}(Fe);let nt,rt,it,st=false,at=false;async function lt(e){if(!at){if(at=true,ke&&Pe.config.forwardConsoleLogsToWS&&void 0!==globalThis.WebSocket&&j("main",globalThis.console,globalThis.location.origin),We||Be(false,"Null moduleConfig"),Pe.config||Be(false,"Null moduleConfig.config"),"function"==typeof e){const t=e(Fe.api);if(t.ready)throw new Error("Module.ready couldn't be redefined.");Object.assign(We,t),Ee(We,t);}else {if("object"!=typeof e)throw new Error("Can't use moduleFactory callback of createDotnetRuntime function.");Ee(We,e);}await async function(e){if(Se){const e=await import(/*! webpackIgnore: true */'process'),t=14;if(e.versions.node.split(".")[0]<t)throw new Error(`NodeJS at '${e.execPath}' has too low version '${e.versions.node}', please use at least ${t}. See also https://aka.ms/dotnet-wasm-features`)}const t=/*! webpackIgnore: true */new URL("_framework/dotnet.js" + String(__spawnjsBundleUrl).replace(/^[^?#]*/, ''), __spawnjsBundleUrl).href,o=t.indexOf("?");var n;if(o>0&&(Pe.modulesUniqueQuery=t.substring(o)),Pe.scriptUrl=t.replace(/\\/g,"/").replace(/[?#].*/,""),Pe.scriptDirectory=(n=Pe.scriptUrl).slice(0,n.lastIndexOf("/"))+"/",Pe.locateFile=e=>"URL"in globalThis&&globalThis.URL!==C?new URL(e,Pe.scriptDirectory).toString():M(e)?e:Pe.scriptDirectory+e,Pe.fetch_like=k,Pe.out=console.log,Pe.err=console.error,Pe.onDownloadResourceProgress=e.onDownloadResourceProgress,ke&&globalThis.navigator){const e=globalThis.navigator,t=e.userAgentData&&e.userAgentData.brands;t&&t.length>0?Pe.isChromium=t.some((e=>"Google Chrome"===e.brand||"Microsoft Edge"===e.brand||"Chromium"===e.brand)):e.userAgent&&(Pe.isChromium=e.userAgent.includes("Chrome"),Pe.isFirefox=e.userAgent.includes("Firefox"));}Ne.require=Se?await import(/*! webpackIgnore: true */'module').then((e=>e.createRequire(/*! webpackIgnore: true */new URL("_framework/dotnet.js" + String(__spawnjsBundleUrl).replace(/^[^?#]*/, ''), __spawnjsBundleUrl).href))):Promise.resolve((()=>{throw new Error("require not supported")})),void 0===globalThis.URL&&(globalThis.URL=C);}(We);}}async function ct(e){return await lt(e),Ze=We.onAbort,Qe=We.onExit,We.onAbort=Ke,We.onExit=Ge,We.ENVIRONMENT_IS_PTHREAD?async function(){((function(){const e=new MessageChannel,t=e.port1,o=e.port2;t.addEventListener("message",(e=>{var n,r;n=JSON.parse(e.data.config),r=JSON.parse(e.data.monoThreadInfo),st?Pe.diagnosticTracing&&b("mono config already received"):(ve(Pe.config,n),Ue.monoThreadInfo=r,xe(),Pe.diagnosticTracing&&b("mono config received"),st=true,Pe.afterConfigLoaded.promise_control.resolve(Pe.config),ke&&n.forwardConsoleLogsToWS&&void 0!==globalThis.WebSocket&&Pe.setup_proxy_console("worker-idle",console,globalThis.location.origin)),t.close(),o.close();}),{once:true}),t.start(),self.postMessage({[l]:{monoCmd:"preload",port:o}},[o]);}))(),await Pe.afterConfigLoaded.promise,function(){const e=Pe.config;e.assets||Be(false,"config.assets must be defined");for(const t of e.assets)X(t),Q[t.behavior]&&z.push(t);}(),setTimeout((async()=>{try{await oe();}catch(e){Xe(1,e);}}),0);const e=dt(),t=await Promise.all(e);return await ut(t),We}():async function(){var e;await Re(We),re();const t=dt();((async function(){try{const e=ee("dotnetwasm");await se(e),e&&e.pendingDownloadInternal&&e.pendingDownloadInternal.response||Be(!1,"Can't load dotnet.native.wasm");const t=await e.pendingDownloadInternal.response,o=t.headers&&t.headers.get?t.headers.get("Content-Type"):void 0;let n;if("function"==typeof WebAssembly.compileStreaming&&"application/wasm"===o)n=await WebAssembly.compileStreaming(t);else {ke&&"application/wasm"!==o&&E('WebAssembly resource does not have the expected content type "application/wasm", so falling back to slower ArrayBuffer instantiation.');const e=await t.arrayBuffer();Pe.diagnosticTracing&&b("instantiate_wasm_module buffered"),n=Ie?await Promise.resolve(new WebAssembly.Module(e)):await WebAssembly.compile(e);}e.pendingDownloadInternal=null,e.pendingDownload=null,e.buffer=null,e.moduleExports=null,Pe.wasmCompilePromise.promise_control.resolve(n);}catch(e){Pe.wasmCompilePromise.promise_control.reject(e);}}))(),setTimeout((async()=>{try{D(),await oe();}catch(e){Xe(1,e);}}),0);const o=await Promise.all(t);return await ut(o),await Ue.dotnetReady.promise,await we(null===(e=Pe.config.resources)||void 0===e?void 0:e.modulesAfterRuntimeReady),await be("onRuntimeReady",[Fe.api]),Le}()}function dt(){const e=ee("js-module-runtime"),t=ee("js-module-native");if(nt&&rt)return [nt,rt,it];"object"==typeof e.moduleExports?nt=e.moduleExports:(Pe.diagnosticTracing&&b(`Attempting to import '${e.resolvedUrl}' for ${e.name}`),nt=import(((s) => typeof s === "string" && s[0] === "." && (s[1] === "/" || (s[1] === "." && s[2] === "/")) ? new URL(s, new URL("_framework/", __spawnjsBundleUrl).href).href : s)(/*! webpackIgnore: true */e.resolvedUrl))),"object"==typeof t.moduleExports?rt=t.moduleExports:(Pe.diagnosticTracing&&b(`Attempting to import '${t.resolvedUrl}' for ${t.name}`),rt=import(((s) => typeof s === "string" && s[0] === "." && (s[1] === "/" || (s[1] === "." && s[2] === "/")) ? new URL(s, new URL("_framework/", __spawnjsBundleUrl).href).href : s)(/*! webpackIgnore: true */t.resolvedUrl)));const o=Y("js-module-diagnostics");return o&&("object"==typeof o.moduleExports?it=o.moduleExports:(Pe.diagnosticTracing&&b(`Attempting to import '${o.resolvedUrl}' for ${o.name}`),it=import(((s) => typeof s === "string" && s[0] === "." && (s[1] === "/" || (s[1] === "." && s[2] === "/")) ? new URL(s, new URL("_framework/", __spawnjsBundleUrl).href).href : s)(/*! webpackIgnore: true */o.resolvedUrl)))),[nt,rt,it]}async function ut(e){const{initializeExports:t,initializeReplacements:o,configureRuntimeStartup:n,configureEmscriptenStartup:r,configureWorkerStartup:i,setRuntimeGlobals:s,passEmscriptenInternals:a}=e[0],{default:l}=e[1],c=e[2];s(Fe),t(Fe),c&&c.setRuntimeGlobals(Fe),await n(We),Pe.runtimeModuleLoaded.promise_control.resolve(),l((e=>(Object.assign(We,{ready:e.ready,__dotnet_runtime:{initializeReplacements:o,configureEmscriptenStartup:r,configureWorkerStartup:i,passEmscriptenInternals:a}}),We))).catch((e=>{if(e.message&&e.message.toLowerCase().includes("out of memory"))throw new Error(".NET runtime has failed to start, because too much memory was requested. Please decrease the memory by adjusting EmccMaximumHeapSize. See also https://aka.ms/dotnet-wasm-features");throw e}));}const ft=new class{withModuleConfig(e){try{return Ee(We,e),this}catch(e){throw Xe(1,e),e}}withOnConfigLoaded(e){try{return Ee(We,{onConfigLoaded:e}),this}catch(e){throw Xe(1,e),e}}withConsoleForwarding(){try{return ve(ze,{forwardConsoleLogsToWS:!0}),this}catch(e){throw Xe(1,e),e}}withExitOnUnhandledError(){try{return ve(ze,{exitOnUnhandledError:!0}),Je(),this}catch(e){throw Xe(1,e),e}}withAsyncFlushOnExit(){try{return ve(ze,{asyncFlushOnExit:!0}),this}catch(e){throw Xe(1,e),e}}withExitCodeLogging(){try{return ve(ze,{logExitCode:!0}),this}catch(e){throw Xe(1,e),e}}withElementOnExit(){try{return ve(ze,{appendElementOnExit:!0}),this}catch(e){throw Xe(1,e),e}}withInteropCleanupOnExit(){try{return ve(ze,{interopCleanupOnExit:!0}),this}catch(e){throw Xe(1,e),e}}withDumpThreadsOnNonZeroExit(){try{return ve(ze,{dumpThreadsOnNonZeroExit:!0}),this}catch(e){throw Xe(1,e),e}}withWaitingForDebugger(e){try{return ve(ze,{waitForDebugger:e}),this}catch(e){throw Xe(1,e),e}}withInterpreterPgo(e,t){try{return ve(ze,{interpreterPgo:e,interpreterPgoSaveDelay:t}),ze.runtimeOptions?ze.runtimeOptions.push("--interp-pgo-recording"):ze.runtimeOptions=["--interp-pgo-recording"],this}catch(e){throw Xe(1,e),e}}withConfig(e){try{return ve(ze,e),this}catch(e){throw Xe(1,e),e}}withConfigSrc(e){try{return e&&"string"==typeof e||Be(!1,"must be file path or URL"),Ee(We,{configSrc:e}),this}catch(e){throw Xe(1,e),e}}withVirtualWorkingDirectory(e){try{return e&&"string"==typeof e||Be(!1,"must be directory path"),ve(ze,{virtualWorkingDirectory:e}),this}catch(e){throw Xe(1,e),e}}withEnvironmentVariable(e,t){try{const o={};return o[e]=t,ve(ze,{environmentVariables:o}),this}catch(e){throw Xe(1,e),e}}withEnvironmentVariables(e){try{return e&&"object"==typeof e||Be(!1,"must be dictionary object"),ve(ze,{environmentVariables:e}),this}catch(e){throw Xe(1,e),e}}withDiagnosticTracing(e){try{return "boolean"!=typeof e&&Be(!1,"must be boolean"),ve(ze,{diagnosticTracing:e}),this}catch(e){throw Xe(1,e),e}}withDebugging(e){try{return null!=e&&"number"==typeof e||Be(!1,"must be number"),ve(ze,{debugLevel:e}),this}catch(e){throw Xe(1,e),e}}withApplicationArguments(...e){try{return e&&Array.isArray(e)||Be(!1,"must be array of strings"),ve(ze,{applicationArguments:e}),this}catch(e){throw Xe(1,e),e}}withRuntimeOptions(e){try{return e&&Array.isArray(e)||Be(!1,"must be array of strings"),ze.runtimeOptions?ze.runtimeOptions.push(...e):ze.runtimeOptions=e,this}catch(e){throw Xe(1,e),e}}withMainAssembly(e){try{return ve(ze,{mainAssemblyName:e}),this}catch(e){throw Xe(1,e),e}}withApplicationArgumentsFromQuery(){try{if(!globalThis.window)throw new Error("Missing window to the query parameters from");if(void 0===globalThis.URLSearchParams)throw new Error("URLSearchParams is supported");const e=new URLSearchParams(globalThis.window.location.search).getAll("arg");return this.withApplicationArguments(...e)}catch(e){throw Xe(1,e),e}}withApplicationEnvironment(e){try{return ve(ze,{applicationEnvironment:e}),this}catch(e){throw Xe(1,e),e}}withApplicationCulture(e){try{return ve(ze,{applicationCulture:e}),this}catch(e){throw Xe(1,e),e}}withResourceLoader(e){try{return Pe.loadBootResource=e,this}catch(e){throw Xe(1,e),e}}async download(){try{await async function(){lt(We),await Re(We),re(),D(),oe(),await Pe.allDownloadsFinished.promise;}();}catch(e){throw Xe(1,e),e}}async create(){try{return this.instance||(this.instance=await async function(){return await ct(We),Fe.api}()),this.instance}catch(e){throw Xe(1,e),e}}async run(){try{return We.config||Be(!1,"Null moduleConfig.config"),this.instance||await this.create(),this.instance.runMainAndExit()}catch(e){throw Xe(1,e),e}}};Ie||"function"==typeof globalThis.URL||Be(false,"This browser/engine doesn't support URL API. Please use a modern version. See also https://aka.ms/dotnet-wasm-features"),"function"!=typeof globalThis.BigInt64Array&&Be(false,"This browser/engine doesn't support BigInt64Array API. Please use a modern version. See also https://aka.ms/dotnet-wasm-features"),ft.withConfig(/*json-start*/{
	  "mainAssemblyName": "SpawnDev.AI.Demo",
	  "resources": {
	    "hash": "sha256-aKIhPxgDLNuYYsiWpp8rq1sMW9CkoXx+XqdhqZcGbgM=",
	    "jsModuleNative": [
	      {
	        "name": "dotnet.native.x19xkhmd7d.js",
	        "moduleExports": dotnet_native_x19xkhmd7d_js
	      }
	    ],
	    "jsModuleRuntime": [
	      {
	        "name": "dotnet.runtime.l54crp4aof.js",
	        "moduleExports": dotnet_runtime_l54crp4aof_js
	      }
	    ],
	    "wasmNative": [
	      {
	        "name": "dotnet.native.nhn7e3q2v5.wasm",
	        "hash": "sha256-q0yzZSlyrWEfYunLQNZNBrt8a8PWqWmI7A18e5eCXKo=",
	        "resolvedUrl": dotnet_native_nhn7e3q2v5_wasm,
	        "cache": "force-cache"
	      }
	    ],
	    "icu": [
	      {
	        "virtualPath": "icudt_CJK.dat",
	        "name": "icudt_CJK.tjcz0u77k5.dat",
	        "hash": "sha256-SZLtQnRc0JkwqHab0VUVP7T3uBPSeYzxzDnpxPpUnHk=",
	        "resolvedUrl": icudt_CJK_tjcz0u77k5_dat,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "icudt_EFIGS.dat",
	        "name": "icudt_EFIGS.tptq2av103.dat",
	        "hash": "sha256-8fItetYY8kQ0ww6oxwTLiT3oXlBwHKumbeP2pRF4yTc=",
	        "resolvedUrl": icudt_EFIGS_tptq2av103_dat,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "icudt_no_CJK.dat",
	        "name": "icudt_no_CJK.lfu7j35m59.dat",
	        "hash": "sha256-L7sV7NEYP37/Qr2FPCePo5cJqRgTXRwGHuwF5Q+0Nfs=",
	        "resolvedUrl": icudt_no_CJK_lfu7j35m59_dat,
	        "cache": "force-cache"
	      }
	    ],
	    "coreAssembly": [
	      {
	        "virtualPath": "System.Private.CoreLib.wasm",
	        "name": "System.Private.CoreLib.awh1m45xga.wasm",
	        "hash": "sha256-2gZZ/UQq9nJRNha1ZH+IPwWQrswvpStRyKTHPqzPHhY=",
	        "resolvedUrl": System_Private_CoreLib_awh1m45xga_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Runtime.InteropServices.JavaScript.wasm",
	        "name": "System.Runtime.InteropServices.JavaScript.i46ak2ioi2.wasm",
	        "hash": "sha256-gjns2gCCatUFnPxBibZ6eruHNqLeESx0On2oaLLHnhA=",
	        "resolvedUrl": System_Runtime_InteropServices_JavaScript_i46ak2ioi2_wasm,
	        "cache": "force-cache"
	      }
	    ],
	    "assembly": [
	      {
	        "virtualPath": "BouncyCastle.Cryptography.wasm",
	        "name": "BouncyCastle.Cryptography.6qnbenkd0k.wasm",
	        "hash": "sha256-IqnVnhA0e0WF9/Ufx8/JIbwvVOGRIsbVT0pJuf86K70=",
	        "resolvedUrl": BouncyCastle_Cryptography_6qnbenkd0k_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "Concentus.wasm",
	        "name": "Concentus.17t2e6w7vi.wasm",
	        "hash": "sha256-s5l6Uv9Aan/iYIpJHfPkUYXHlRf4zqEmOx7I2oa+AkI=",
	        "resolvedUrl": Concentus_17t2e6w7vi_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "DnsClient.wasm",
	        "name": "DnsClient.7sic17ztch.wasm",
	        "hash": "sha256-F3dZ3NYYdk5VvY3HUqpSuhvzGqynmxs+rkei8P2Svho=",
	        "resolvedUrl": DnsClient_7sic17ztch_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "ILGPU.Algorithms.wasm",
	        "name": "ILGPU.Algorithms.aq691gxfjs.wasm",
	        "hash": "sha256-rsQbFRH7mDjedn479sr9qWcLoNeATBLZC/lZkgGfwrI=",
	        "resolvedUrl": ILGPU_Algorithms_aq691gxfjs_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "ILGPU.wasm",
	        "name": "ILGPU.liup4d8tw6.wasm",
	        "hash": "sha256-vf4gapDi4IFtavF5hIzL9f1FAY3S9yhmcqF0f+M5ANg=",
	        "resolvedUrl": ILGPU_liup4d8tw6_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "Microsoft.AspNetCore.Authorization.wasm",
	        "name": "Microsoft.AspNetCore.Authorization.xxc1yudev3.wasm",
	        "hash": "sha256-Ox5SEg0pbNCN9zhYmUR0Ah39fX2dtPuFgbnvt8+WwYg=",
	        "resolvedUrl": Microsoft_AspNetCore_Authorization_xxc1yudev3_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "Microsoft.AspNetCore.Components.wasm",
	        "name": "Microsoft.AspNetCore.Components.528v0zo5nb.wasm",
	        "hash": "sha256-jWZOuXoo51hQFfvcxKuesXlGkKNULyYK8X+Ov562iWA=",
	        "resolvedUrl": Microsoft_AspNetCore_Components_528v0zo5nb_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "Microsoft.AspNetCore.Components.Forms.wasm",
	        "name": "Microsoft.AspNetCore.Components.Forms.yd83w6ix6d.wasm",
	        "hash": "sha256-yloqy01RBZvGvjSrHKf2giOD8Pz+xSI7vcPFjoWcENs=",
	        "resolvedUrl": Microsoft_AspNetCore_Components_Forms_yd83w6ix6d_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "Microsoft.AspNetCore.Components.Web.wasm",
	        "name": "Microsoft.AspNetCore.Components.Web.dfn3zmx451.wasm",
	        "hash": "sha256-pzu/ZFfTH6uQiQTvQIwyboAug88VxKlddUY2+CE70w8=",
	        "resolvedUrl": Microsoft_AspNetCore_Components_Web_dfn3zmx451_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "Microsoft.AspNetCore.Metadata.wasm",
	        "name": "Microsoft.AspNetCore.Metadata.j1qwbzpw1e.wasm",
	        "hash": "sha256-Kc1wrty3LXzDgt2kBmfIpvoOTj+tcqQPPL+haWK4MNI=",
	        "resolvedUrl": Microsoft_AspNetCore_Metadata_j1qwbzpw1e_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "Microsoft.CSharp.wasm",
	        "name": "Microsoft.CSharp.b8jz1m7w4f.wasm",
	        "hash": "sha256-5Ypho8OAn4ueWMs3ZqBM8oEe1RNqGG6T77Vmz5ENG90=",
	        "resolvedUrl": Microsoft_CSharp_b8jz1m7w4f_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "Microsoft.Extensions.Configuration.Abstractions.wasm",
	        "name": "Microsoft.Extensions.Configuration.Abstractions.rz61i9n0vm.wasm",
	        "hash": "sha256-WaAgww5vsNLuV04gxdiTHd3htqv7PjDylarKAtQF6w8=",
	        "resolvedUrl": Microsoft_Extensions_Configuration_Abstractions_rz61i9n0vm_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "Microsoft.Extensions.Configuration.Binder.wasm",
	        "name": "Microsoft.Extensions.Configuration.Binder.l8q8pcvfk3.wasm",
	        "hash": "sha256-1U+/Rk1uk2AHjyss86ypNJOeiJQXAvF2nSTOJ8sDlOc=",
	        "resolvedUrl": Microsoft_Extensions_Configuration_Binder_l8q8pcvfk3_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "Microsoft.Extensions.Configuration.wasm",
	        "name": "Microsoft.Extensions.Configuration.pbespk3kwy.wasm",
	        "hash": "sha256-hfCLLU/ww71knyW59jBVOty+0/XJHmSn3kap3AUp5e8=",
	        "resolvedUrl": Microsoft_Extensions_Configuration_pbespk3kwy_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "Microsoft.Extensions.DependencyInjection.wasm",
	        "name": "Microsoft.Extensions.DependencyInjection.1csp6fbkqw.wasm",
	        "hash": "sha256-T5KXsm1B4cKDP/JVTFQGq2EAECpUGEd4zE/Z5Guy9Do=",
	        "resolvedUrl": Microsoft_Extensions_DependencyInjection_1csp6fbkqw_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "Microsoft.Extensions.DependencyInjection.Abstractions.wasm",
	        "name": "Microsoft.Extensions.DependencyInjection.Abstractions.l8x20pxlu9.wasm",
	        "hash": "sha256-xWg6T8Aq75UL4e1SwGaSbPopi1o6/L3kcHwDjoizFIQ=",
	        "resolvedUrl": Microsoft_Extensions_DependencyInjection_Abstractions_l8x20pxlu9_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "Microsoft.Extensions.Diagnostics.Abstractions.wasm",
	        "name": "Microsoft.Extensions.Diagnostics.Abstractions.01a6aa5zda.wasm",
	        "hash": "sha256-vMX9zrgE3gDEUDdaXpfIRarcMzWrseP6ComgAvrMOww=",
	        "resolvedUrl": Microsoft_Extensions_Diagnostics_Abstractions_01a6aa5zda_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "Microsoft.Extensions.Diagnostics.wasm",
	        "name": "Microsoft.Extensions.Diagnostics.ep0tnwd7if.wasm",
	        "hash": "sha256-0i+s+QWFqGQ6c9dr3mPlszPeh5yEDKThg7JvyRcpoNs=",
	        "resolvedUrl": Microsoft_Extensions_Diagnostics_ep0tnwd7if_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "Microsoft.Extensions.Logging.Abstractions.wasm",
	        "name": "Microsoft.Extensions.Logging.Abstractions.69x9xebsap.wasm",
	        "hash": "sha256-ZoZT4QcFp8XUyYGPyF0gJpBhmoz1bE1LTjPD2965uVI=",
	        "resolvedUrl": Microsoft_Extensions_Logging_Abstractions_69x9xebsap_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "Microsoft.Extensions.Options.ConfigurationExtensions.wasm",
	        "name": "Microsoft.Extensions.Options.ConfigurationExtensions.3u6f83r13d.wasm",
	        "hash": "sha256-pUusldP/TPPgPSwSz4cnyCYWzD58pHLJ8bnG+QPUTfA=",
	        "resolvedUrl": Microsoft_Extensions_Options_ConfigurationExtensions_3u6f83r13d_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "Microsoft.Extensions.Options.wasm",
	        "name": "Microsoft.Extensions.Options.z1ujt50edq.wasm",
	        "hash": "sha256-GfAoHQFp1rHLG9TYdjmk6wVsnSHhYt8TRiLrLvbiFac=",
	        "resolvedUrl": Microsoft_Extensions_Options_z1ujt50edq_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "Microsoft.Extensions.Primitives.wasm",
	        "name": "Microsoft.Extensions.Primitives.j6600wovde.wasm",
	        "hash": "sha256-S9+s3logtFdF8Ok4GmqXd5lJrjE3ymukyRTziySJvvQ=",
	        "resolvedUrl": Microsoft_Extensions_Primitives_j6600wovde_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "Microsoft.Extensions.Validation.wasm",
	        "name": "Microsoft.Extensions.Validation.2jmbnugzqz.wasm",
	        "hash": "sha256-zrWOknsfnApFbsUsLlcgINNNFFyT5aFf4NxywvYLJMw=",
	        "resolvedUrl": Microsoft_Extensions_Validation_2jmbnugzqz_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "Microsoft.JSInterop.wasm",
	        "name": "Microsoft.JSInterop.zf31lz53tp.wasm",
	        "hash": "sha256-UYe5vLPJ+4Sir7RwOoofy8jFbLEYjGrY8C997WY0Hdw=",
	        "resolvedUrl": Microsoft_JSInterop_zf31lz53tp_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "Microsoft.VisualBasic.Core.wasm",
	        "name": "Microsoft.VisualBasic.Core.2gvbq980qx.wasm",
	        "hash": "sha256-Du62KOjeKeSDhssO7ReXOfx/d66dmLbr2DfMD1a2cIc=",
	        "resolvedUrl": Microsoft_VisualBasic_Core_2gvbq980qx_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "Microsoft.VisualBasic.wasm",
	        "name": "Microsoft.VisualBasic.g77qnw0nxo.wasm",
	        "hash": "sha256-/F2tArGnbqcP6LY5oWGh0tQlnucaPUJ8jOcYnSSQqIQ=",
	        "resolvedUrl": Microsoft_VisualBasic_g77qnw0nxo_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "Microsoft.Win32.Primitives.wasm",
	        "name": "Microsoft.Win32.Primitives.306holwey4.wasm",
	        "hash": "sha256-Xbvhi/vPuu23NkS6goFmkKI4RDF94Dqqxbep2Ndh8U4=",
	        "resolvedUrl": Microsoft_Win32_Primitives_306holwey4_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "Microsoft.Win32.Registry.wasm",
	        "name": "Microsoft.Win32.Registry.aklutgaz6n.wasm",
	        "hash": "sha256-qqVyg0RSqos2xozDxlLMxhyOoWA6kR7ryUSGBxfspYA=",
	        "resolvedUrl": Microsoft_Win32_Registry_aklutgaz6n_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "SIPSorcery.wasm",
	        "name": "SIPSorcery.jha01pq9ac.wasm",
	        "hash": "sha256-6UWaqixr2bCx+TbOHWXtDHYWUJBZkbL+sNbB/q+1l48=",
	        "resolvedUrl": SIPSorcery_jha01pq9ac_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "SIPSorceryMedia.Abstractions.wasm",
	        "name": "SIPSorceryMedia.Abstractions.evfg4tvmuu.wasm",
	        "hash": "sha256-psMWDnBifjyCcYC5pnkGJ4xTqBfUANlbT0BNmhlTU8I=",
	        "resolvedUrl": SIPSorceryMedia_Abstractions_evfg4tvmuu_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "SpawnDev.AI.wasm",
	        "name": "SpawnDev.AI.7j11p4c0zu.wasm",
	        "hash": "sha256-A8c7hiRJk00X3GfhpvT7Mj5wtm+PGW+kzZYDSiBJmD8=",
	        "resolvedUrl": SpawnDev_AI_7j11p4c0zu_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "SpawnDev.AI.Demo.wasm",
	        "name": "SpawnDev.AI.Demo.27wuyoy7dj.wasm",
	        "hash": "sha256-gl+2Ccn0r0iC8JQY/t7TLgVl6txuahaWy9mUyjxKvpc=",
	        "resolvedUrl": SpawnDev_AI_Demo_27wuyoy7dj_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "SpawnDev.AI.Server.wasm",
	        "name": "SpawnDev.AI.Server.cpklttetng.wasm",
	        "hash": "sha256-EE1iA+InN6dFp/tx3cZl6GT2fHUJIj6BAoR0SrXs6dw=",
	        "resolvedUrl": SpawnDev_AI_Server_cpklttetng_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "SpawnDev.AsyncFileSystem.wasm",
	        "name": "SpawnDev.AsyncFileSystem.mw69p8v9lf.wasm",
	        "hash": "sha256-ymsfGxKdm7LTC75FSCAnxRAFYvZMgIIIJ/NF8NBLzPQ=",
	        "resolvedUrl": SpawnDev_AsyncFileSystem_mw69p8v9lf_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "SpawnDev.BackgroundServices.wasm",
	        "name": "SpawnDev.BackgroundServices.1yeryblw74.wasm",
	        "hash": "sha256-l700IkrNgn3VOTRpLDeYJmH14vPVY1zHyc320gtyX7I=",
	        "resolvedUrl": SpawnDev_BackgroundServices_1yeryblw74_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "SpawnDev.ILGPU.ML.Kernels.wasm",
	        "name": "SpawnDev.ILGPU.ML.Kernels.1g693nxivg.wasm",
	        "hash": "sha256-4bd4TfvxLN0l8pbFqISHZEIGE+viuG9dxSqrEw4SKgY=",
	        "resolvedUrl": SpawnDev_ILGPU_ML_Kernels_1g693nxivg_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "SpawnDev.ILGPU.ML.wasm",
	        "name": "SpawnDev.ILGPU.ML.gnd25pytoy.wasm",
	        "hash": "sha256-nDr5Ju0apFgpxHsKc2VRQmepQG+qCYEk9Q8tinuGwpg=",
	        "resolvedUrl": SpawnDev_ILGPU_ML_gnd25pytoy_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "SpawnDev.ILGPU.wasm",
	        "name": "SpawnDev.ILGPU.r2kw1a2uqk.wasm",
	        "hash": "sha256-o9busUUoP40mxudjV8ZqnB875rqYpb99mwYkHoSadcQ=",
	        "resolvedUrl": SpawnDev_ILGPU_r2kw1a2uqk_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "SpawnDev.MultiMedia.wasm",
	        "name": "SpawnDev.MultiMedia.vnqy8zfw0y.wasm",
	        "hash": "sha256-heATLDOKV7qTVktBC/QBcv5Dzq4qDA/NjILhtkopWBo=",
	        "resolvedUrl": SpawnDev_MultiMedia_vnqy8zfw0y_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "SpawnDev.Phonemizer.wasm",
	        "name": "SpawnDev.Phonemizer.14wgzuo4bh.wasm",
	        "hash": "sha256-kcENO2+R5892LdGC1a0z9ODjlnQ8XlKWaxgbtvWZq24=",
	        "resolvedUrl": SpawnDev_Phonemizer_14wgzuo4bh_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "SpawnDev.RTC.wasm",
	        "name": "SpawnDev.RTC.g7mo8nj1cx.wasm",
	        "hash": "sha256-lEUAlDNtyoWayBoWgdrNp7QIobXx1SBiyEMYuxTCa1I=",
	        "resolvedUrl": SpawnDev_RTC_g7mo8nj1cx_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "SpawnDev.Reachy.Browser.wasm",
	        "name": "SpawnDev.Reachy.Browser.ypekdfyuoq.wasm",
	        "hash": "sha256-eg+JR6mq1rGnXbgLGTLxS2qPvgaX8a2JVDV2kRcD+jY=",
	        "resolvedUrl": SpawnDev_Reachy_Browser_ypekdfyuoq_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "SpawnDev.Reachy.wasm",
	        "name": "SpawnDev.Reachy.dkqcij70dh.wasm",
	        "hash": "sha256-gwCVeOWeMSiQ6lX6/H1qoKrYPdZQF6pE6hxCyzJHpfk=",
	        "resolvedUrl": SpawnDev_Reachy_dkqcij70dh_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "SpawnDev.SpawnJS.Cryptography.wasm",
	        "name": "SpawnDev.SpawnJS.Cryptography.p1nnxceh4d.wasm",
	        "hash": "sha256-k5rEm5lOIQru71cXstKmw5hcFTUPG0HihSDUFeboinU=",
	        "resolvedUrl": SpawnDev_SpawnJS_Cryptography_p1nnxceh4d_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "SpawnDev.SpawnJS.RazorRenderer.wasm",
	        "name": "SpawnDev.SpawnJS.RazorRenderer.g9225apikm.wasm",
	        "hash": "sha256-9BShLtbitcRmwTp06M2ObNkwzwnSwljfpOghkB3ww/E=",
	        "resolvedUrl": SpawnDev_SpawnJS_RazorRenderer_g9225apikm_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "SpawnDev.SpawnJS.WebWorkers.wasm",
	        "name": "SpawnDev.SpawnJS.WebWorkers.ei7q050dgs.wasm",
	        "hash": "sha256-hhzR/GI896UPCD5eiw6e20q2EM10swgU+RDzu7epkAE=",
	        "resolvedUrl": SpawnDev_SpawnJS_WebWorkers_ei7q050dgs_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "SpawnDev.SpawnJS.wasm",
	        "name": "SpawnDev.SpawnJS.dz0e90aa2b.wasm",
	        "hash": "sha256-hzrsSIBtzpHAwH4hxcUDMBRqZTlwAETlLQKq/MH9hFs=",
	        "resolvedUrl": SpawnDev_SpawnJS_dz0e90aa2b_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.wasm",
	        "name": "System.5pltsfh7d6.wasm",
	        "hash": "sha256-5+R07drp0nXRxskbWh651AFmor77G8NvjfGGFa7d9l4=",
	        "resolvedUrl": System_5pltsfh7d6_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.AppContext.wasm",
	        "name": "System.AppContext.1qn44uok8u.wasm",
	        "hash": "sha256-53Kwwyszo4zGPZMYcc1xYhtrvUd4pST65F/v650Own4=",
	        "resolvedUrl": System_AppContext_1qn44uok8u_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Buffers.wasm",
	        "name": "System.Buffers.ktd3c43b6t.wasm",
	        "hash": "sha256-uHQ0IeRanSMKgCTnwZohqzs1YolxKBFYWYXvdH3UN6w=",
	        "resolvedUrl": System_Buffers_ktd3c43b6t_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Collections.Concurrent.wasm",
	        "name": "System.Collections.Concurrent.0d1qshk5dy.wasm",
	        "hash": "sha256-ZIlOnz5lzBMrR9t3rhvkEU6Fu3fBqfRiIF/6e4bXeJc=",
	        "resolvedUrl": System_Collections_Concurrent_0d1qshk5dy_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Collections.Immutable.wasm",
	        "name": "System.Collections.Immutable.yhvlwp7p5r.wasm",
	        "hash": "sha256-tmYsKYnyDPAw6/2locIe+/STkPdnjdO4Gc4nwp0V1bU=",
	        "resolvedUrl": System_Collections_Immutable_yhvlwp7p5r_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Collections.NonGeneric.wasm",
	        "name": "System.Collections.NonGeneric.xa8d15t1l9.wasm",
	        "hash": "sha256-SVCkQ/l7ErtTxEuOsM0UWhPHbWgi/WxoOh8Sz5KFl8A=",
	        "resolvedUrl": System_Collections_NonGeneric_xa8d15t1l9_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Collections.Specialized.wasm",
	        "name": "System.Collections.Specialized.ox0kp3vabs.wasm",
	        "hash": "sha256-RKk05CvV1yGxk6ILqIlJPje5L1azftAO20oa/3E0m64=",
	        "resolvedUrl": System_Collections_Specialized_ox0kp3vabs_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Collections.wasm",
	        "name": "System.Collections.ud0baarrgg.wasm",
	        "hash": "sha256-svgp7WPqrfxWX8vnBhSD5qsCYv2Uj9U5IvjTkbt1NL4=",
	        "resolvedUrl": System_Collections_ud0baarrgg_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.ComponentModel.Annotations.wasm",
	        "name": "System.ComponentModel.Annotations.vt9rn5vi5g.wasm",
	        "hash": "sha256-g4VupMouyuURzMAVRomOkeNXZGrJNPkBmXmH8stfqgo=",
	        "resolvedUrl": System_ComponentModel_Annotations_vt9rn5vi5g_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.ComponentModel.DataAnnotations.wasm",
	        "name": "System.ComponentModel.DataAnnotations.qpeniwtcbd.wasm",
	        "hash": "sha256-wrOuZkBHW1K8Y+duPP3rtbMPvJIcWlYs6Exfy6+DZfc=",
	        "resolvedUrl": System_ComponentModel_DataAnnotations_qpeniwtcbd_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.ComponentModel.EventBasedAsync.wasm",
	        "name": "System.ComponentModel.EventBasedAsync.dx61es99k0.wasm",
	        "hash": "sha256-UWdNj4Dgru5p52kAmSss/OWFbetQlFKjCyY0pauVJQ8=",
	        "resolvedUrl": System_ComponentModel_EventBasedAsync_dx61es99k0_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.ComponentModel.Primitives.wasm",
	        "name": "System.ComponentModel.Primitives.cik0bl0eub.wasm",
	        "hash": "sha256-1Eabe4785aoDgWYixXYSO+r7J141/Bi6bW2dUFRZJzg=",
	        "resolvedUrl": System_ComponentModel_Primitives_cik0bl0eub_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.ComponentModel.TypeConverter.wasm",
	        "name": "System.ComponentModel.TypeConverter.7k1huilazh.wasm",
	        "hash": "sha256-2acxc1UJ8OzZdHCWPylKrfGm9axG87rSMuLMvJvSOIA=",
	        "resolvedUrl": System_ComponentModel_TypeConverter_7k1huilazh_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.ComponentModel.wasm",
	        "name": "System.ComponentModel.zdo4chxn24.wasm",
	        "hash": "sha256-d5Sm9srfUNFh4kkh3bYErcJhNnOQRdKm2YkGgDkudOw=",
	        "resolvedUrl": System_ComponentModel_zdo4chxn24_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Configuration.wasm",
	        "name": "System.Configuration.73f4j1sq0f.wasm",
	        "hash": "sha256-Y/zY1mtykw4sGF89J1lbSbpPOvMGB/P4yugQ85ZycE8=",
	        "resolvedUrl": System_Configuration_73f4j1sq0f_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Console.wasm",
	        "name": "System.Console.3f2zoque7h.wasm",
	        "hash": "sha256-/xZLYpPanikn0Y+TdDjDl0BboseG/CFAl83E4kNs2n4=",
	        "resolvedUrl": System_Console_3f2zoque7h_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Core.wasm",
	        "name": "System.Core.a15ponqgc4.wasm",
	        "hash": "sha256-QqbaI8bvQaKKph68XP04qQmv6nSW/onGUPTQVLJdJqQ=",
	        "resolvedUrl": System_Core_a15ponqgc4_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Data.Common.wasm",
	        "name": "System.Data.Common.m32xofula9.wasm",
	        "hash": "sha256-HqP0F4ObXnffc2s5y1rzIPQogWI3qC5ie3f9Nm4WEdk=",
	        "resolvedUrl": System_Data_Common_m32xofula9_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Data.DataSetExtensions.wasm",
	        "name": "System.Data.DataSetExtensions.qbadmiibeb.wasm",
	        "hash": "sha256-ekw9p9APuLq6+BXxT2MIO/tMAwzSnCcZiYuVykdJEZs=",
	        "resolvedUrl": System_Data_DataSetExtensions_qbadmiibeb_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Data.wasm",
	        "name": "System.Data.agirrkfzza.wasm",
	        "hash": "sha256-KhHc6txeJJV7QADq6OPOzCS6hLXOhmwujCZAzTyrXqc=",
	        "resolvedUrl": System_Data_agirrkfzza_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Diagnostics.Contracts.wasm",
	        "name": "System.Diagnostics.Contracts.m1pum4dyqw.wasm",
	        "hash": "sha256-tm85MSCvglXZrquz0xIWhNEVCUZ5USdcMh6FmOI7RHk=",
	        "resolvedUrl": System_Diagnostics_Contracts_m1pum4dyqw_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Diagnostics.Debug.wasm",
	        "name": "System.Diagnostics.Debug.ic83vvzn24.wasm",
	        "hash": "sha256-/mdwVs7BQfj2bBtv6HCl0wRs0wqUBYDeM/Zeu5KX2LY=",
	        "resolvedUrl": System_Diagnostics_Debug_ic83vvzn24_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Diagnostics.DiagnosticSource.wasm",
	        "name": "System.Diagnostics.DiagnosticSource.6yaz592kg9.wasm",
	        "hash": "sha256-0tRXguT3TpWXLnxcnucFYxboHndlpXmJi6sWtQL3GxE=",
	        "resolvedUrl": System_Diagnostics_DiagnosticSource_6yaz592kg9_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Diagnostics.FileVersionInfo.wasm",
	        "name": "System.Diagnostics.FileVersionInfo.d1jwx2admk.wasm",
	        "hash": "sha256-YRFAJt6hYQ0PYhkqhah8PAiLF7TpklLFnJeF9Za75ws=",
	        "resolvedUrl": System_Diagnostics_FileVersionInfo_d1jwx2admk_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Diagnostics.Process.wasm",
	        "name": "System.Diagnostics.Process.9euxpb12me.wasm",
	        "hash": "sha256-35I4rMTSKLHpbv78L2e5509Tly3WvGNUFRRwix9xZ9U=",
	        "resolvedUrl": System_Diagnostics_Process_9euxpb12me_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Diagnostics.StackTrace.wasm",
	        "name": "System.Diagnostics.StackTrace.6baa7nuvpp.wasm",
	        "hash": "sha256-shVaw9A2iSl+eocEDiL0dpyPW6gwphDfnZ/zy8XORXc=",
	        "resolvedUrl": System_Diagnostics_StackTrace_6baa7nuvpp_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Diagnostics.TextWriterTraceListener.wasm",
	        "name": "System.Diagnostics.TextWriterTraceListener.cdnt50v9os.wasm",
	        "hash": "sha256-kHCQT1RJhydm1jXEz59PopFtHRwyw4y0Af6vE0Um554=",
	        "resolvedUrl": System_Diagnostics_TextWriterTraceListener_cdnt50v9os_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Diagnostics.Tools.wasm",
	        "name": "System.Diagnostics.Tools.t3m1l39e6p.wasm",
	        "hash": "sha256-KVfUO0oKU3AFCPX9OxAjaiEsp3VtUAgqh7Nf2kU3ePs=",
	        "resolvedUrl": System_Diagnostics_Tools_t3m1l39e6p_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Diagnostics.TraceSource.wasm",
	        "name": "System.Diagnostics.TraceSource.zrv18lfl38.wasm",
	        "hash": "sha256-HwNuWIB6e9kXMq4AD0gzd56j8w7QjAFNLiGJjck6fKs=",
	        "resolvedUrl": System_Diagnostics_TraceSource_zrv18lfl38_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Diagnostics.Tracing.wasm",
	        "name": "System.Diagnostics.Tracing.zzhdvwot6d.wasm",
	        "hash": "sha256-X1v5TJI00a80BgPGNh+jQ0zEdobchGipFW/vMPmGsCU=",
	        "resolvedUrl": System_Diagnostics_Tracing_zzhdvwot6d_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Drawing.Primitives.wasm",
	        "name": "System.Drawing.Primitives.tbull4omkp.wasm",
	        "hash": "sha256-N66gzFJ6ow33YxPuViEL2SKVcat1gvUZTE4Zu94LYxY=",
	        "resolvedUrl": System_Drawing_Primitives_tbull4omkp_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Drawing.wasm",
	        "name": "System.Drawing.pwdlro8g7h.wasm",
	        "hash": "sha256-qRSK88rOnGEMig3o/UeAo7JH5272+SwlZ+wuf4YWups=",
	        "resolvedUrl": System_Drawing_pwdlro8g7h_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Dynamic.Runtime.wasm",
	        "name": "System.Dynamic.Runtime.4ntfh56y3z.wasm",
	        "hash": "sha256-0AhyWrxSs/M7tKA9S3bQPKfAZRQW6o4qyHmbuzOK8gU=",
	        "resolvedUrl": System_Dynamic_Runtime_4ntfh56y3z_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Formats.Asn1.wasm",
	        "name": "System.Formats.Asn1.gl06028xme.wasm",
	        "hash": "sha256-fK/JEKuYDoz5Fv8z4NgIrM2Aesru3WJz8JCe0vR8jJI=",
	        "resolvedUrl": System_Formats_Asn1_gl06028xme_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Formats.Tar.wasm",
	        "name": "System.Formats.Tar.augpvsg902.wasm",
	        "hash": "sha256-gtBPxrInzd4X39fyeWeZqdOVcNxQO8sJqIRMKfp6eTk=",
	        "resolvedUrl": System_Formats_Tar_augpvsg902_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Globalization.Calendars.wasm",
	        "name": "System.Globalization.Calendars.59zw885ogu.wasm",
	        "hash": "sha256-efJigBexzoVr4cUo0DmbEs0a7GIp/2kGezZbTAm0aMQ=",
	        "resolvedUrl": System_Globalization_Calendars_59zw885ogu_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Globalization.Extensions.wasm",
	        "name": "System.Globalization.Extensions.6nmvvbd3r5.wasm",
	        "hash": "sha256-Yp/zQcJjZo9SNGgNpD5nvyI21/Rrde0/NyNysDdZtsw=",
	        "resolvedUrl": System_Globalization_Extensions_6nmvvbd3r5_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Globalization.wasm",
	        "name": "System.Globalization.st6asri8gu.wasm",
	        "hash": "sha256-8LYSSGz2rnOfNfpGflVEhRT20+EwP9pLNezpIYu7Drg=",
	        "resolvedUrl": System_Globalization_st6asri8gu_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.IO.Compression.Brotli.wasm",
	        "name": "System.IO.Compression.Brotli.16ej7nkjei.wasm",
	        "hash": "sha256-hw54eW2kUzn6Wxa8HejbKcXQvHB9OlNR+4PUzUYHRGQ=",
	        "resolvedUrl": System_IO_Compression_Brotli_16ej7nkjei_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.IO.Compression.FileSystem.wasm",
	        "name": "System.IO.Compression.FileSystem.y6naxhapip.wasm",
	        "hash": "sha256-6hjbG5iUFvgiQIhM93ptcIfmEwihug6nKWYETmnfNiE=",
	        "resolvedUrl": System_IO_Compression_FileSystem_y6naxhapip_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.IO.Compression.ZipFile.wasm",
	        "name": "System.IO.Compression.ZipFile.u7y0hfdv3u.wasm",
	        "hash": "sha256-Ooq8Vdhh2FFPK2ZoujNFdFTaYvjXntPYHdf8Vsgbm9w=",
	        "resolvedUrl": System_IO_Compression_ZipFile_u7y0hfdv3u_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.IO.Compression.wasm",
	        "name": "System.IO.Compression.s15cnne27f.wasm",
	        "hash": "sha256-cMhCBwRvrqi7aHD/rEoYKwPZKOitum9VHgwZPeSp0uE=",
	        "resolvedUrl": System_IO_Compression_s15cnne27f_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.IO.FileSystem.AccessControl.wasm",
	        "name": "System.IO.FileSystem.AccessControl.nds4w91mjx.wasm",
	        "hash": "sha256-q9x2nYx2Pn4PbnG/bXbrsrOJfQ9RF1s9dC/CzvsCGyY=",
	        "resolvedUrl": System_IO_FileSystem_AccessControl_nds4w91mjx_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.IO.FileSystem.DriveInfo.wasm",
	        "name": "System.IO.FileSystem.DriveInfo.u5l4u1hfje.wasm",
	        "hash": "sha256-IpY//k74vmI0JNGQEGTlxym/OAAS5ioPOmThJFv2FFo=",
	        "resolvedUrl": System_IO_FileSystem_DriveInfo_u5l4u1hfje_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.IO.FileSystem.Primitives.wasm",
	        "name": "System.IO.FileSystem.Primitives.0raac75vf2.wasm",
	        "hash": "sha256-FJPejer0r2/M7fUSCeXJjkQrNx/Eeykz+i6oqRoRxfE=",
	        "resolvedUrl": System_IO_FileSystem_Primitives_0raac75vf2_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.IO.FileSystem.Watcher.wasm",
	        "name": "System.IO.FileSystem.Watcher.r9o2reivhr.wasm",
	        "hash": "sha256-oUW/XjPpV2eqfZ/wdUM8fvyUynP4G5/tZzht9dAaiso=",
	        "resolvedUrl": System_IO_FileSystem_Watcher_r9o2reivhr_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.IO.FileSystem.wasm",
	        "name": "System.IO.FileSystem.hjfsh05g0h.wasm",
	        "hash": "sha256-U8FUB5/3HMfQ017kgzgjRIng9uiNoWbmQ5AiR+wrt/k=",
	        "resolvedUrl": System_IO_FileSystem_hjfsh05g0h_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.IO.IsolatedStorage.wasm",
	        "name": "System.IO.IsolatedStorage.8jil3noepi.wasm",
	        "hash": "sha256-FPCS0s/MoDhbIC3k8fKuVNvPjL9h6q1+aEiFmrmcB18=",
	        "resolvedUrl": System_IO_IsolatedStorage_8jil3noepi_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.IO.MemoryMappedFiles.wasm",
	        "name": "System.IO.MemoryMappedFiles.bdbv8tkkuz.wasm",
	        "hash": "sha256-Tydcu2VRoktlzJoj10JL8LXkHtFgZjKv1IXwJH+41mY=",
	        "resolvedUrl": System_IO_MemoryMappedFiles_bdbv8tkkuz_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.IO.Pipelines.wasm",
	        "name": "System.IO.Pipelines.2j5qlcz86b.wasm",
	        "hash": "sha256-frO/pjIAHsJ6bRTID/Mm2lILpKNoKQPcByOCfTi/17w=",
	        "resolvedUrl": System_IO_Pipelines_2j5qlcz86b_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.IO.Pipes.AccessControl.wasm",
	        "name": "System.IO.Pipes.AccessControl.0b9gr52f6r.wasm",
	        "hash": "sha256-5F01wws22jPiN2UfFfEfAywsoO0VMshLZTkNV7+B3K4=",
	        "resolvedUrl": System_IO_Pipes_AccessControl_0b9gr52f6r_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.IO.Pipes.wasm",
	        "name": "System.IO.Pipes.tach20unsy.wasm",
	        "hash": "sha256-hTpv1FZyGE9DW/jv8F90jReG3dZ/OOCrFGPsAEKkvbI=",
	        "resolvedUrl": System_IO_Pipes_tach20unsy_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.IO.UnmanagedMemoryStream.wasm",
	        "name": "System.IO.UnmanagedMemoryStream.4293nnpy9p.wasm",
	        "hash": "sha256-ZGwxSKRsxsPUZz+aBDZnwLj+OzyBcQCntPAVRj+ySpo=",
	        "resolvedUrl": System_IO_UnmanagedMemoryStream_4293nnpy9p_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.IO.wasm",
	        "name": "System.IO.chzh0cy84l.wasm",
	        "hash": "sha256-IGIpERW5TCbb7glPinE5Mnbdz2hvz6T+x5UYijbUrrc=",
	        "resolvedUrl": System_IO_chzh0cy84l_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Linq.AsyncEnumerable.wasm",
	        "name": "System.Linq.AsyncEnumerable.fe8bng7bbj.wasm",
	        "hash": "sha256-R+ZMAC4/o0otBhjqy7gAmpsEtkPEsThMASfaGGwytYQ=",
	        "resolvedUrl": System_Linq_AsyncEnumerable_fe8bng7bbj_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Linq.Expressions.wasm",
	        "name": "System.Linq.Expressions.8yaw7ubz2w.wasm",
	        "hash": "sha256-cA7Em9XnKA44MMoCMQO4Zup8GseoEOGeF9FkDDp5qlE=",
	        "resolvedUrl": System_Linq_Expressions_8yaw7ubz2w_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Linq.Parallel.wasm",
	        "name": "System.Linq.Parallel.470a8af0ph.wasm",
	        "hash": "sha256-gIAS0+CNDFGkMloH7dx+XbLPSVCzZgAnUG3yFldiqtM=",
	        "resolvedUrl": System_Linq_Parallel_470a8af0ph_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Linq.Queryable.wasm",
	        "name": "System.Linq.Queryable.o1xtl5yoai.wasm",
	        "hash": "sha256-jNWso7Frf1ASfNh1HF+RZEhQ28ojqgz9+OQOx43b0Ec=",
	        "resolvedUrl": System_Linq_Queryable_o1xtl5yoai_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Linq.wasm",
	        "name": "System.Linq.pk5ssrjgou.wasm",
	        "hash": "sha256-x9zsa06NE07v1tEEcbNvcqux/+LsWChb7DQ4n6b0jbc=",
	        "resolvedUrl": System_Linq_pk5ssrjgou_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Memory.wasm",
	        "name": "System.Memory.5j1qoiremd.wasm",
	        "hash": "sha256-QVqR7Mm67f9O4yYZHGhB6sffZEt1ywKWVLXYzeAmrDY=",
	        "resolvedUrl": System_Memory_5j1qoiremd_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Net.Http.Json.wasm",
	        "name": "System.Net.Http.Json.gtc0qqhhvd.wasm",
	        "hash": "sha256-5JIkI0ieYTAhqeclow8gHI5NfM/758m0Jh+I/IvUi94=",
	        "resolvedUrl": System_Net_Http_Json_gtc0qqhhvd_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Net.Http.wasm",
	        "name": "System.Net.Http.fuxbkyqleh.wasm",
	        "hash": "sha256-6UPoyBgwrTHTdm8CwQhG5+Es/5x+mllcib18lV5Rvek=",
	        "resolvedUrl": System_Net_Http_fuxbkyqleh_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Net.HttpListener.wasm",
	        "name": "System.Net.HttpListener.k6ougt0aot.wasm",
	        "hash": "sha256-7PlOLZNOmM0PFyGjxvuxvUKdadAYKsT4tbx/u4TDNcQ=",
	        "resolvedUrl": System_Net_HttpListener_k6ougt0aot_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Net.Mail.wasm",
	        "name": "System.Net.Mail.j76t59upuj.wasm",
	        "hash": "sha256-r812tUC3Z+57pZXgAzNkJxGotoiIO/Wvu7bNhEmZIfU=",
	        "resolvedUrl": System_Net_Mail_j76t59upuj_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Net.NameResolution.wasm",
	        "name": "System.Net.NameResolution.y1tpv4fogl.wasm",
	        "hash": "sha256-Vl7jm9jBwtc0TFr584Ob1Cot3+8uPwAKe0VeGMuKnZo=",
	        "resolvedUrl": System_Net_NameResolution_y1tpv4fogl_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Net.NetworkInformation.wasm",
	        "name": "System.Net.NetworkInformation.nkra6rbbyy.wasm",
	        "hash": "sha256-FyytDt2pAJBFkqXmp74g7ygiMODQaRncreVhBlmOJaI=",
	        "resolvedUrl": System_Net_NetworkInformation_nkra6rbbyy_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Net.Ping.wasm",
	        "name": "System.Net.Ping.5cgji5jtu4.wasm",
	        "hash": "sha256-dc/Je0pJfZp31RYROfr6t/9nNEiFijuFkLUW0SAouWc=",
	        "resolvedUrl": System_Net_Ping_5cgji5jtu4_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Net.Primitives.wasm",
	        "name": "System.Net.Primitives.v6meumvg4b.wasm",
	        "hash": "sha256-10183p//XddUStMQyJRBtajVAjuOzmhLb2NM64PLzx0=",
	        "resolvedUrl": System_Net_Primitives_v6meumvg4b_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Net.Quic.wasm",
	        "name": "System.Net.Quic.skhr06c4cd.wasm",
	        "hash": "sha256-vCmRf5F90EE06t/i74BmrsqWTpyRqXyPDGp0byW8FFA=",
	        "resolvedUrl": System_Net_Quic_skhr06c4cd_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Net.Requests.wasm",
	        "name": "System.Net.Requests.5ixeckqjzn.wasm",
	        "hash": "sha256-46LntQiYv9+ORnirffQbxYRn35z4cL8nXSyXKmRpSS8=",
	        "resolvedUrl": System_Net_Requests_5ixeckqjzn_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Net.Security.wasm",
	        "name": "System.Net.Security.dog7ljfpbn.wasm",
	        "hash": "sha256-0x5JvKir6YeoduPZxmbKg915ePPHUYusDcqKTdBHBdQ=",
	        "resolvedUrl": System_Net_Security_dog7ljfpbn_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Net.ServerSentEvents.wasm",
	        "name": "System.Net.ServerSentEvents.qk3alqci3v.wasm",
	        "hash": "sha256-ZrK1vEHusXqzckx+jSZeXipi7yxhlTkpVPhvlcw/078=",
	        "resolvedUrl": System_Net_ServerSentEvents_qk3alqci3v_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Net.ServicePoint.wasm",
	        "name": "System.Net.ServicePoint.8fwhqqkray.wasm",
	        "hash": "sha256-ZMCrIyFw6dsmd7TWJSsw3gJWCSk1y3Icq2lyuXAX1GE=",
	        "resolvedUrl": System_Net_ServicePoint_8fwhqqkray_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Net.Sockets.wasm",
	        "name": "System.Net.Sockets.5hbu4pce50.wasm",
	        "hash": "sha256-Z6LoStVcGbqauDSyLOi8zt7r+KrMjY7OHgSulacxIRE=",
	        "resolvedUrl": System_Net_Sockets_5hbu4pce50_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Net.WebClient.wasm",
	        "name": "System.Net.WebClient.9yrlmkwyxo.wasm",
	        "hash": "sha256-waYf5ir+TNodC6GM8HgFKRXj4B9Q5KChCjr8pSiU03w=",
	        "resolvedUrl": System_Net_WebClient_9yrlmkwyxo_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Net.WebHeaderCollection.wasm",
	        "name": "System.Net.WebHeaderCollection.ytmf2sna1i.wasm",
	        "hash": "sha256-qrwVF7pauU2/A6X5SzGKyDtv/OxYz8hPvifWer3HawY=",
	        "resolvedUrl": System_Net_WebHeaderCollection_ytmf2sna1i_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Net.WebProxy.wasm",
	        "name": "System.Net.WebProxy.iatxvjaryx.wasm",
	        "hash": "sha256-duJ1mkGGker7NS/3bpgz9RMx/amPpN459Wi6CFEwAIk=",
	        "resolvedUrl": System_Net_WebProxy_iatxvjaryx_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Net.WebSockets.Client.wasm",
	        "name": "System.Net.WebSockets.Client.qrsr94qo0i.wasm",
	        "hash": "sha256-ZqOKS92io1g/ufA/WN6su5V3jSK+B44HzZQTTLh/jBA=",
	        "resolvedUrl": System_Net_WebSockets_Client_qrsr94qo0i_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Net.WebSockets.wasm",
	        "name": "System.Net.WebSockets.jwb0l3lqdo.wasm",
	        "hash": "sha256-Qy3mPAAUgfo6owzJnN3PiC1rKPZ7DWHPV9flyWhX7u4=",
	        "resolvedUrl": System_Net_WebSockets_jwb0l3lqdo_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Net.wasm",
	        "name": "System.Net.mvvivxrphp.wasm",
	        "hash": "sha256-HvtoOvAR5BXUaLW1BwAt2EXKjgEWibFd4mf665lC4GQ=",
	        "resolvedUrl": System_Net_mvvivxrphp_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Numerics.Vectors.wasm",
	        "name": "System.Numerics.Vectors.rsl0xynrn8.wasm",
	        "hash": "sha256-pdhlwayk5fyT/LvcMx2zzGH09PXeYybD4Z+CsOPwuWY=",
	        "resolvedUrl": System_Numerics_Vectors_rsl0xynrn8_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Numerics.wasm",
	        "name": "System.Numerics.k59e2wpgnt.wasm",
	        "hash": "sha256-KIjm/WzLqSG6ksgdniyMjmeeV/ylHGtDrE07yiHKBek=",
	        "resolvedUrl": System_Numerics_k59e2wpgnt_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.ObjectModel.wasm",
	        "name": "System.ObjectModel.2m3o7wywsh.wasm",
	        "hash": "sha256-ttAezyOMhdqjRg48w3am6m+rWcWnoqer6ISMPFzS5C4=",
	        "resolvedUrl": System_ObjectModel_2m3o7wywsh_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Private.DataContractSerialization.wasm",
	        "name": "System.Private.DataContractSerialization.ib0fzsrg4f.wasm",
	        "hash": "sha256-oq3/pzs7szeec+Sgv8tCsD5s2tWzDb7o88PjRiAZH84=",
	        "resolvedUrl": System_Private_DataContractSerialization_ib0fzsrg4f_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Private.Uri.wasm",
	        "name": "System.Private.Uri.216i2r3ke2.wasm",
	        "hash": "sha256-Bq1Pxci1CJhr46K3Pi2/KFAICz4ozP6z8nqhYvSO+AY=",
	        "resolvedUrl": System_Private_Uri_216i2r3ke2_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Private.Xml.Linq.wasm",
	        "name": "System.Private.Xml.Linq.55k70lcpv3.wasm",
	        "hash": "sha256-udWIqiyyDCxSyuw9U3FNIEiLdyu2lcizDVG7L0ZhxVE=",
	        "resolvedUrl": System_Private_Xml_Linq_55k70lcpv3_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Private.Xml.wasm",
	        "name": "System.Private.Xml.jzjau7uy88.wasm",
	        "hash": "sha256-UcL8m9Kv22erS9WqfmelT2iV/qoBsbFZw+ZBzQow8Aw=",
	        "resolvedUrl": System_Private_Xml_jzjau7uy88_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Reflection.DispatchProxy.wasm",
	        "name": "System.Reflection.DispatchProxy.9pthrofoi2.wasm",
	        "hash": "sha256-YwS+QRx4CmqKqhhZFke71H/kAfihR98pY0GdSr6fti0=",
	        "resolvedUrl": System_Reflection_DispatchProxy_9pthrofoi2_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Reflection.Emit.ILGeneration.wasm",
	        "name": "System.Reflection.Emit.ILGeneration.nfq0xqtuv1.wasm",
	        "hash": "sha256-0z6G8Z/UP9dhZ+j4rCZY6ySsbkxz8L58bpFcArkPAQM=",
	        "resolvedUrl": System_Reflection_Emit_ILGeneration_nfq0xqtuv1_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Reflection.Emit.Lightweight.wasm",
	        "name": "System.Reflection.Emit.Lightweight.bw3apkjkbz.wasm",
	        "hash": "sha256-xRRxxIpZtznOzhz4HMzYXF1Wy7z9idLtkeSUMamREeI=",
	        "resolvedUrl": System_Reflection_Emit_Lightweight_bw3apkjkbz_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Reflection.Emit.wasm",
	        "name": "System.Reflection.Emit.ns9d8fja45.wasm",
	        "hash": "sha256-18bKopA+DGEgp7TcGi2pLJjdyIzvrGq8N1vAmN7XUg0=",
	        "resolvedUrl": System_Reflection_Emit_ns9d8fja45_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Reflection.Extensions.wasm",
	        "name": "System.Reflection.Extensions.06kswe16l2.wasm",
	        "hash": "sha256-6AJxIwzPk0H3NhdxqSwsJ08QiulLzVpFmOzXLl7wRFo=",
	        "resolvedUrl": System_Reflection_Extensions_06kswe16l2_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Reflection.Metadata.wasm",
	        "name": "System.Reflection.Metadata.ncci03uavv.wasm",
	        "hash": "sha256-B1vabSKSQC58KDBjL1k0Wt3+1CwOoIxOsorpZzwVwHo=",
	        "resolvedUrl": System_Reflection_Metadata_ncci03uavv_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Reflection.Primitives.wasm",
	        "name": "System.Reflection.Primitives.4qshqi8nx8.wasm",
	        "hash": "sha256-rM1nuh/5+AsLmebCPJf6k5durn3PtDqJ3NtrpA+67Y8=",
	        "resolvedUrl": System_Reflection_Primitives_4qshqi8nx8_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Reflection.TypeExtensions.wasm",
	        "name": "System.Reflection.TypeExtensions.bgejrblcpq.wasm",
	        "hash": "sha256-6yY/mgetwuwtDMltTtdYRBbK3UtBdzLANsUiZsZU4Uk=",
	        "resolvedUrl": System_Reflection_TypeExtensions_bgejrblcpq_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Reflection.wasm",
	        "name": "System.Reflection.q5pph6ivt1.wasm",
	        "hash": "sha256-nrTfOXlmBh910iqihbEWG4Kmf2PKc56CfjBzTu4PZRQ=",
	        "resolvedUrl": System_Reflection_q5pph6ivt1_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Resources.Reader.wasm",
	        "name": "System.Resources.Reader.9h4ramafl0.wasm",
	        "hash": "sha256-k+6gATeJoi6rvpRtqNFi5+VabLeLZzpqX57E4p8+hAI=",
	        "resolvedUrl": System_Resources_Reader_9h4ramafl0_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Resources.ResourceManager.wasm",
	        "name": "System.Resources.ResourceManager.zrir5h1umk.wasm",
	        "hash": "sha256-Mc+WGCTJMxD2dkM/nMz0JnuOJoVjHa8cKNH8pfC6XGE=",
	        "resolvedUrl": System_Resources_ResourceManager_zrir5h1umk_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Resources.Writer.wasm",
	        "name": "System.Resources.Writer.akihx3f4iu.wasm",
	        "hash": "sha256-xuoArpouP4Sj+2xKU7SGYWmrL3qW6VodW9gFduYSMg4=",
	        "resolvedUrl": System_Resources_Writer_akihx3f4iu_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Runtime.CompilerServices.Unsafe.wasm",
	        "name": "System.Runtime.CompilerServices.Unsafe.jdv4r4rlct.wasm",
	        "hash": "sha256-1/JzV1OQhrMRqvwKPW0Wy3CBG+uNzm1S1tauTTSxrLQ=",
	        "resolvedUrl": System_Runtime_CompilerServices_Unsafe_jdv4r4rlct_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Runtime.CompilerServices.VisualC.wasm",
	        "name": "System.Runtime.CompilerServices.VisualC.do64y64gw2.wasm",
	        "hash": "sha256-zXRytV3EYtQ0A5h1cDcznOfY9ulf1Dgxeq+PrHHxIYI=",
	        "resolvedUrl": System_Runtime_CompilerServices_VisualC_do64y64gw2_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Runtime.Extensions.wasm",
	        "name": "System.Runtime.Extensions.pzcfr28hvm.wasm",
	        "hash": "sha256-hfJVKsChQWc6FuMwjXYPv1T+SBVJjpBlYDETWnC2ek0=",
	        "resolvedUrl": System_Runtime_Extensions_pzcfr28hvm_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Runtime.Handles.wasm",
	        "name": "System.Runtime.Handles.ezzw1a2mjx.wasm",
	        "hash": "sha256-1ti12N/tL+vm92rX+AbSCtSVL1Q99UqyCDJUjI7rL1g=",
	        "resolvedUrl": System_Runtime_Handles_ezzw1a2mjx_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Runtime.InteropServices.RuntimeInformation.wasm",
	        "name": "System.Runtime.InteropServices.RuntimeInformation.9aq4cmflh6.wasm",
	        "hash": "sha256-782Ig4aEIoTWHzKexDfwLPUEunGzCClq9KMJDQEvP2k=",
	        "resolvedUrl": System_Runtime_InteropServices_RuntimeInformation_9aq4cmflh6_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Runtime.InteropServices.wasm",
	        "name": "System.Runtime.InteropServices.fjh44i42r8.wasm",
	        "hash": "sha256-NQJjZHVKScSI05YiHX0G/NkMwTh1+sqdX+2CR0KtDZg=",
	        "resolvedUrl": System_Runtime_InteropServices_fjh44i42r8_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Runtime.Intrinsics.wasm",
	        "name": "System.Runtime.Intrinsics.wgyu1wp5m9.wasm",
	        "hash": "sha256-APtNRzouiN4yaAMV31N9p5y54rjocegBObo69RojDbk=",
	        "resolvedUrl": System_Runtime_Intrinsics_wgyu1wp5m9_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Runtime.Loader.wasm",
	        "name": "System.Runtime.Loader.a3qwhbpxwd.wasm",
	        "hash": "sha256-6ia9kQ7mt6XyYy8kOUvYXBVtD9wIG1BOV5EAmvSgS7o=",
	        "resolvedUrl": System_Runtime_Loader_a3qwhbpxwd_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Runtime.Numerics.wasm",
	        "name": "System.Runtime.Numerics.x8cxdo5l5k.wasm",
	        "hash": "sha256-vyaQBEdMUBnyk11vZLRQWwB8hbukq/OTrP41VpcyQQk=",
	        "resolvedUrl": System_Runtime_Numerics_x8cxdo5l5k_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Runtime.Serialization.wasm",
	        "name": "System.Runtime.Serialization.2acnwkgkfe.wasm",
	        "hash": "sha256-6o1+4O6kGGVAGkG0EFnZuRHwHvfJFA4uX9HMvxI+PwE=",
	        "resolvedUrl": System_Runtime_Serialization_2acnwkgkfe_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Runtime.Serialization.Formatters.wasm",
	        "name": "System.Runtime.Serialization.Formatters.z05d0r794d.wasm",
	        "hash": "sha256-TanV4MI48gbMGEZRqhqkrPJwh/h0eroFGGCMGyQv5wo=",
	        "resolvedUrl": System_Runtime_Serialization_Formatters_z05d0r794d_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Runtime.Serialization.Json.wasm",
	        "name": "System.Runtime.Serialization.Json.d66rmb0eo4.wasm",
	        "hash": "sha256-Bbr7FaiAWgYctaTNMIuPwJf+/tkMRVq+m1JzDcjysu8=",
	        "resolvedUrl": System_Runtime_Serialization_Json_d66rmb0eo4_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Runtime.Serialization.Primitives.wasm",
	        "name": "System.Runtime.Serialization.Primitives.glvnlxc1k6.wasm",
	        "hash": "sha256-tFgZfeDdgsZz6zMVwsgVagUvz0AJOECkPOyfArVs95A=",
	        "resolvedUrl": System_Runtime_Serialization_Primitives_glvnlxc1k6_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Runtime.Serialization.Xml.wasm",
	        "name": "System.Runtime.Serialization.Xml.ytza9l0qpl.wasm",
	        "hash": "sha256-5nB9zlUamGVBckuo8dVA2gEVwSC0KBrIFwQQMJIuVAA=",
	        "resolvedUrl": System_Runtime_Serialization_Xml_ytza9l0qpl_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Runtime.wasm",
	        "name": "System.Runtime.powqjx2y2q.wasm",
	        "hash": "sha256-ByE6GEKyu/KQRehLUIjhVw/B0Xwz/qCW2X5X/gFHAto=",
	        "resolvedUrl": System_Runtime_powqjx2y2q_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Security.wasm",
	        "name": "System.Security.31ltijon83.wasm",
	        "hash": "sha256-STLuxWqsEhHqU8/5ZSkxn0EQa1tslL6yZZqpotVLEw0=",
	        "resolvedUrl": System_Security_31ltijon83_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Security.AccessControl.wasm",
	        "name": "System.Security.AccessControl.dtrxwl1f9q.wasm",
	        "hash": "sha256-75DeCOV3Yj6jOe4Nyng0AZQQ0+i2zBGj8rAIs/JteWU=",
	        "resolvedUrl": System_Security_AccessControl_dtrxwl1f9q_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Security.Claims.wasm",
	        "name": "System.Security.Claims.e9zc8spble.wasm",
	        "hash": "sha256-fnrdDG+HScupdXVOCgu2Ypy7RaDrcBiKhcjztKhC33Q=",
	        "resolvedUrl": System_Security_Claims_e9zc8spble_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Security.Cryptography.wasm",
	        "name": "System.Security.Cryptography.5r11nnairr.wasm",
	        "hash": "sha256-IRLhWKGG0txZNShTmGMckfeynip4hg5bo2fg5QHRkB4=",
	        "resolvedUrl": System_Security_Cryptography_5r11nnairr_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Security.Cryptography.Algorithms.wasm",
	        "name": "System.Security.Cryptography.Algorithms.42run2w17y.wasm",
	        "hash": "sha256-fONX4vXCYRgl4VDlbsCHh3qCo2LfczxEulMafvRvJlI=",
	        "resolvedUrl": System_Security_Cryptography_Algorithms_42run2w17y_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Security.Cryptography.Cng.wasm",
	        "name": "System.Security.Cryptography.Cng.ecsi5ct4qt.wasm",
	        "hash": "sha256-AvtGZNdFhi7V0dwZCcBs1lYKAUtw4UH8dJ09tN3MzLU=",
	        "resolvedUrl": System_Security_Cryptography_Cng_ecsi5ct4qt_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Security.Cryptography.Csp.wasm",
	        "name": "System.Security.Cryptography.Csp.45z77yg6vq.wasm",
	        "hash": "sha256-qFzQozuOd5QMAPKV4IyiVaYRPEh+whPC8gX1pa/xOJU=",
	        "resolvedUrl": System_Security_Cryptography_Csp_45z77yg6vq_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Security.Cryptography.Encoding.wasm",
	        "name": "System.Security.Cryptography.Encoding.ypvf3damwz.wasm",
	        "hash": "sha256-VqV+FYN/mHpzJ3kXygilLIaXfu8AoGletjlJu+MXB+8=",
	        "resolvedUrl": System_Security_Cryptography_Encoding_ypvf3damwz_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Security.Cryptography.OpenSsl.wasm",
	        "name": "System.Security.Cryptography.OpenSsl.10sodzdw3q.wasm",
	        "hash": "sha256-wQwKCqSlXNlKAMVaXS13EnigwL1RhnWoksPlz/kafEs=",
	        "resolvedUrl": System_Security_Cryptography_OpenSsl_10sodzdw3q_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Security.Cryptography.Primitives.wasm",
	        "name": "System.Security.Cryptography.Primitives.zwxo4rn99p.wasm",
	        "hash": "sha256-s0Fv8ZbU8/Q2mhcVVPD4x7RiVuDM+b8CfzA6NqlI88Y=",
	        "resolvedUrl": System_Security_Cryptography_Primitives_zwxo4rn99p_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Security.Cryptography.X509Certificates.wasm",
	        "name": "System.Security.Cryptography.X509Certificates.vozkxy3mwc.wasm",
	        "hash": "sha256-rypt7TIUKhc4O7NKqBasIr+fLeZm8hPXnWWfCL7m3ek=",
	        "resolvedUrl": System_Security_Cryptography_X509Certificates_vozkxy3mwc_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Security.Principal.Windows.wasm",
	        "name": "System.Security.Principal.Windows.gg45zbk2kn.wasm",
	        "hash": "sha256-0HTjculrCAs5Gp0ENgkm3jaTN/uR6W7Rlonz7lGNMqE=",
	        "resolvedUrl": System_Security_Principal_Windows_gg45zbk2kn_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Security.Principal.wasm",
	        "name": "System.Security.Principal.wk6v31tl9e.wasm",
	        "hash": "sha256-8DWxcbnnALSzcfeV68vutx0BexcUnmF0ysj3ZFD0kcE=",
	        "resolvedUrl": System_Security_Principal_wk6v31tl9e_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Security.SecureString.wasm",
	        "name": "System.Security.SecureString.wjszk1rste.wasm",
	        "hash": "sha256-tJwAadao846x+Or+onh9jpIDuSwhEDayeMQrKjeNFGE=",
	        "resolvedUrl": System_Security_SecureString_wjszk1rste_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.ServiceModel.Web.wasm",
	        "name": "System.ServiceModel.Web.w14gbmywyl.wasm",
	        "hash": "sha256-fGSCzpzQyP7KWpuYh8hGQAYBrgZ3gJ+DMfq5meBqzpU=",
	        "resolvedUrl": System_ServiceModel_Web_w14gbmywyl_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.ServiceProcess.wasm",
	        "name": "System.ServiceProcess.l4f61209bp.wasm",
	        "hash": "sha256-FbtCe7Ei2WdNVj1znKHFa4B5Z8aOpzzYKEPFsm9FHBQ=",
	        "resolvedUrl": System_ServiceProcess_l4f61209bp_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Text.Encoding.CodePages.wasm",
	        "name": "System.Text.Encoding.CodePages.5mg8jbfuy5.wasm",
	        "hash": "sha256-HXXVId+Fp1cR9AdSTM0bKc+wQRtARDY5FuKm54d0zV8=",
	        "resolvedUrl": System_Text_Encoding_CodePages_5mg8jbfuy5_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Text.Encoding.Extensions.wasm",
	        "name": "System.Text.Encoding.Extensions.t2crbj1ybi.wasm",
	        "hash": "sha256-5RzuZ5yBDLJyDNi92rIVGplEQLvVODlkV4GTHREXSVY=",
	        "resolvedUrl": System_Text_Encoding_Extensions_t2crbj1ybi_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Text.Encoding.wasm",
	        "name": "System.Text.Encoding.qaykt4r6hz.wasm",
	        "hash": "sha256-oucp0PeYvH0K2xgIWbFwAL0LaV2sQufRy0DF49FDAhU=",
	        "resolvedUrl": System_Text_Encoding_qaykt4r6hz_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Text.Encodings.Web.wasm",
	        "name": "System.Text.Encodings.Web.1h5r59d15v.wasm",
	        "hash": "sha256-i7IZQWpuc8qAKHm8s4IcuvPNNS020n6+sjdOzY3dfHY=",
	        "resolvedUrl": System_Text_Encodings_Web_1h5r59d15v_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Text.Json.wasm",
	        "name": "System.Text.Json.e673apfr69.wasm",
	        "hash": "sha256-6roWlKbG2+ek9aPizdIJFkS95gtTWm5Httvw7ExH6oU=",
	        "resolvedUrl": System_Text_Json_e673apfr69_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Text.RegularExpressions.wasm",
	        "name": "System.Text.RegularExpressions.fyrkmgdb3l.wasm",
	        "hash": "sha256-eY9LWgQaaxi2zs98GTDDj8NFjZfXclRHGYJQhTnRVMw=",
	        "resolvedUrl": System_Text_RegularExpressions_fyrkmgdb3l_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Threading.wasm",
	        "name": "System.Threading.7344zfff66.wasm",
	        "hash": "sha256-szyZ9MwmxClfh50szW1aIYg2pJ0taLG6/A9vR7XSZDY=",
	        "resolvedUrl": System_Threading_7344zfff66_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Threading.AccessControl.wasm",
	        "name": "System.Threading.AccessControl.7p4y18tjc3.wasm",
	        "hash": "sha256-S50yxGvRRLE8XJOq77QCrsqBQnE1+D2RpDWwYNzShRg=",
	        "resolvedUrl": System_Threading_AccessControl_7p4y18tjc3_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Threading.Channels.wasm",
	        "name": "System.Threading.Channels.f223rwq2jb.wasm",
	        "hash": "sha256-yTdiG5vtBbas175fnrsThw/HXUP3IKAdrDXLjkPQp2A=",
	        "resolvedUrl": System_Threading_Channels_f223rwq2jb_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Threading.Overlapped.wasm",
	        "name": "System.Threading.Overlapped.bpecdx2e66.wasm",
	        "hash": "sha256-kTm34gp2F9zfTHKvk6sO2Cpfro0ag1MLEeJ+IZyXwU0=",
	        "resolvedUrl": System_Threading_Overlapped_bpecdx2e66_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Threading.Tasks.Dataflow.wasm",
	        "name": "System.Threading.Tasks.Dataflow.gszp8swcij.wasm",
	        "hash": "sha256-cHlE/y+3UKozrNXFYQqSGG6RvCRrUOB0S9hdBoxpDyc=",
	        "resolvedUrl": System_Threading_Tasks_Dataflow_gszp8swcij_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Threading.Tasks.Extensions.wasm",
	        "name": "System.Threading.Tasks.Extensions.6bjdsuafmh.wasm",
	        "hash": "sha256-/ijjvVYIjpqGM9pi9saRMkpkGIqYpX2eigHGoEpU/cI=",
	        "resolvedUrl": System_Threading_Tasks_Extensions_6bjdsuafmh_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Threading.Tasks.Parallel.wasm",
	        "name": "System.Threading.Tasks.Parallel.vzf81ufza7.wasm",
	        "hash": "sha256-+4s53eV3petS9mGEd6ETXg1Wpa6hGYUWRAE+eLWfS6w=",
	        "resolvedUrl": System_Threading_Tasks_Parallel_vzf81ufza7_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Threading.Tasks.wasm",
	        "name": "System.Threading.Tasks.zmafx12asy.wasm",
	        "hash": "sha256-ZRe8kbeJnGyGpyp09r2RqONmk1qFD1p2NCD6ufsOPTM=",
	        "resolvedUrl": System_Threading_Tasks_zmafx12asy_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Threading.Thread.wasm",
	        "name": "System.Threading.Thread.6ysrquyrem.wasm",
	        "hash": "sha256-Tj3UPMEyzXcJbSyYqXEOxwvUBU4lQdOp4jAkSclUFdk=",
	        "resolvedUrl": System_Threading_Thread_6ysrquyrem_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Threading.ThreadPool.wasm",
	        "name": "System.Threading.ThreadPool.aznafrlh8f.wasm",
	        "hash": "sha256-Gh12d06KpLSib/TWHq70fUNg7G6eD/mUaDbOTac/gY8=",
	        "resolvedUrl": System_Threading_ThreadPool_aznafrlh8f_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Threading.Timer.wasm",
	        "name": "System.Threading.Timer.ovontyky2w.wasm",
	        "hash": "sha256-tKI1xQzi83xvily8/2UBhROVYZMxsSA+guRSoqI/tdE=",
	        "resolvedUrl": System_Threading_Timer_ovontyky2w_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Transactions.wasm",
	        "name": "System.Transactions.04cpi1qgv8.wasm",
	        "hash": "sha256-cGA7FP1ilPmCZFhb9x2qFiBgOP9p08APHpdTo7CJifs=",
	        "resolvedUrl": System_Transactions_04cpi1qgv8_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Transactions.Local.wasm",
	        "name": "System.Transactions.Local.55lgn73eaq.wasm",
	        "hash": "sha256-CXJaPC5WwyVtbQXSjgJZ126RsNhLnr4/uQXHwmdSDhQ=",
	        "resolvedUrl": System_Transactions_Local_55lgn73eaq_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.ValueTuple.wasm",
	        "name": "System.ValueTuple.r6rjv7zgai.wasm",
	        "hash": "sha256-YzvYbOyqYZRVdvlGx0ZhKSTt8kcB4eZjKQizHTPMG6g=",
	        "resolvedUrl": System_ValueTuple_r6rjv7zgai_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Web.wasm",
	        "name": "System.Web.5kg5j03v4e.wasm",
	        "hash": "sha256-FcadTYnHvcha4L3hAxz/nt+9YeCRy9TdEuX+SD5DMK8=",
	        "resolvedUrl": System_Web_5kg5j03v4e_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Web.HttpUtility.wasm",
	        "name": "System.Web.HttpUtility.wfh2q2m40u.wasm",
	        "hash": "sha256-zMZ9XBDQxKhwUEBab4hkvM98yTDBdwtRTkPYchzaHe4=",
	        "resolvedUrl": System_Web_HttpUtility_wfh2q2m40u_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Windows.wasm",
	        "name": "System.Windows.t9srr0oh8z.wasm",
	        "hash": "sha256-H334GswQfHC7WYCAQmm7iNUCwDfMG1T2WuqI6dpprhA=",
	        "resolvedUrl": System_Windows_t9srr0oh8z_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Xml.Linq.wasm",
	        "name": "System.Xml.Linq.c37rw32ke2.wasm",
	        "hash": "sha256-qIgYms0KCkhGkmctw446TYyFp79nfGwy2AWctuIAn90=",
	        "resolvedUrl": System_Xml_Linq_c37rw32ke2_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Xml.ReaderWriter.wasm",
	        "name": "System.Xml.ReaderWriter.hjipr6o8e8.wasm",
	        "hash": "sha256-44KwhMsgsu3NGlhkh0HlYzzpgBPG2Yb098PEnkvh5Jk=",
	        "resolvedUrl": System_Xml_ReaderWriter_hjipr6o8e8_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Xml.Serialization.wasm",
	        "name": "System.Xml.Serialization.vgaojic1y3.wasm",
	        "hash": "sha256-ATpXfOjULMXU5n0FmUgYAjf9ji0E0zIonjaYUCkVRTY=",
	        "resolvedUrl": System_Xml_Serialization_vgaojic1y3_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Xml.XDocument.wasm",
	        "name": "System.Xml.XDocument.0znl6eliw6.wasm",
	        "hash": "sha256-nPriQHQhQNlEAAD5PH/XODufZ7CbIcTraCItghrCjl8=",
	        "resolvedUrl": System_Xml_XDocument_0znl6eliw6_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Xml.XPath.wasm",
	        "name": "System.Xml.XPath.0fiux3wlxc.wasm",
	        "hash": "sha256-vKURsQ3qFMYO5lA2JxSLJ0/HRh6sHhfyLbHHoON+wXU=",
	        "resolvedUrl": System_Xml_XPath_0fiux3wlxc_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Xml.XPath.XDocument.wasm",
	        "name": "System.Xml.XPath.XDocument.34yievlbh5.wasm",
	        "hash": "sha256-zciTXrj9Yi7WvM/aRehemJAanSd8mfLQXIVymoElxfY=",
	        "resolvedUrl": System_Xml_XPath_XDocument_34yievlbh5_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Xml.XmlDocument.wasm",
	        "name": "System.Xml.XmlDocument.a7ih9y1927.wasm",
	        "hash": "sha256-ZjcqCf+TdSF45bOeUz/a1Wd+bjuGF7c11MkoxmVobKQ=",
	        "resolvedUrl": System_Xml_XmlDocument_a7ih9y1927_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Xml.XmlSerializer.wasm",
	        "name": "System.Xml.XmlSerializer.zw1d5ck66d.wasm",
	        "hash": "sha256-DSA62nhqa6nEtDiliakl5Oa6IZF7+GhcE4U38Vs4ZBk=",
	        "resolvedUrl": System_Xml_XmlSerializer_zw1d5ck66d_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "System.Xml.wasm",
	        "name": "System.Xml.n9yqof0ae0.wasm",
	        "hash": "sha256-BZwpVNQym2rzAo5VnqKcuiA/g5z/VCV3ElRhA/9OwJg=",
	        "resolvedUrl": System_Xml_n9yqof0ae0_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "WindowsBase.wasm",
	        "name": "WindowsBase.dc3atr2he1.wasm",
	        "hash": "sha256-bRhAu5SaxHFKBK7nq4B7l4XmRwbL9FkceFHjI0PqPK8=",
	        "resolvedUrl": WindowsBase_dc3atr2he1_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "mscorlib.wasm",
	        "name": "mscorlib.ufp82kajh9.wasm",
	        "hash": "sha256-yqRYl3NTr8Jq25wU2IOm+XD0NJenCY9A9Hcv7esp300=",
	        "resolvedUrl": mscorlib_ufp82kajh9_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "netstandard.wasm",
	        "name": "netstandard.1j8cebucov.wasm",
	        "hash": "sha256-0494gHZdx/rW5BckWf1IXZk65YQLiHPqttCANfLl5mc=",
	        "resolvedUrl": netstandard_1j8cebucov_wasm,
	        "cache": "force-cache"
	      },
	      {
	        "virtualPath": "websocket-sharp.wasm",
	        "name": "websocket-sharp.hxolgqcoj5.wasm",
	        "hash": "sha256-ixbQzKVBepGWvsSiiv1XPMGu9/6Qiz03/lcIwo3YJt4=",
	        "resolvedUrl": websocket_sharp_hxolgqcoj5_wasm,
	        "cache": "force-cache"
	      }
	    ],
	    "libraryInitializers": [
	      {
	        "name": "SpawnDev.SpawnJS.kamlhbo8li.lib.module.js",
	        "moduleExports": ___2F_SpawnDev_SpawnJS_kamlhbo8li_lib_module_js
	      }
	    ],
	    "modulesAfterRuntimeReady": [
	      {
	        "name": "../SpawnDev.SpawnJS.kamlhbo8li.lib.module.js",
	        "moduleExports": ___2F_SpawnDev_SpawnJS_kamlhbo8li_lib_module_js
	      }
	    ]
	  },
	  "debugLevel": 0,
	  "globalizationMode": "sharded",
	  "extensions": {
	    "blazor": {}
	  },
	  "runtimeConfig": {
	    "runtimeOptions": {
	      "configProperties": {
	        "System.Diagnostics.Debugger.IsSupported": false,
	        "System.Diagnostics.Metrics.Meter.IsSupported": false,
	        "System.Diagnostics.Tracing.EventSource.IsSupported": false,
	        "System.GC.Server": true,
	        "System.Globalization.Invariant": false,
	        "System.TimeZoneInfo.Invariant": false,
	        "System.Linq.Enumerable.IsSizeOptimized": true,
	        "System.Net.Http.EnableActivityPropagation": false,
	        "System.Net.Http.WasmEnableStreamingResponse": true,
	        "System.Net.SocketsHttpHandler.Http3Support": false,
	        "System.Reflection.Metadata.MetadataUpdater.IsSupported": false,
	        "System.Resources.UseSystemResourceKeys": true,
	        "System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization": false,
	        "System.Text.Encoding.EnableUnsafeUTF7Encoding": false,
	        "System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault": true
	      }
	    }
	  }
	}/*json-end*/);

	const configureBoot = undefined;

	// SpawnDev.SpawnJS.WebWorkers - classic/module bundle loader (Rollup ENTRY)
	// -----------------------------------------------------------------------------
	// The MSBuild bundle task copies this file into the bundler-friendly publish's
	// wwwroot (next to spawndev.spawnjs.webworkers.event-holder.js and _framework/)
	// and Rollup bundles it into main.module.js (es) + main.classic.js (umd).
	//
	// The event-holder import is FIRST (side-effect) and load-bearing: it registers
	// SharedWorker/ServiceWorker event listeners at top-level sync eval so early
	// events (onconnect, install, fetch, ...) are captured and held while the async
	// .Net runtime boots below. It must evaluate before the dotnet module graph.

	// Asset URLs (assemblies, dotnet.native.wasm, ICU .dat) are supplied by the bundle's
	// frameworkAssetsPlugin as `new URL('_framework/<name>', import.meta.url)` - i.e. resolved
	// against THIS bundle's own location, pointing at the existing _framework output that ships
	// beside it. Rollup rewrites import.meta.url per format (native in the es bundle; a
	// document.currentScript / self.location shim in the classic bundle), so it self-resolves:
	//   - <script src=".../main.classic.js">  -> .../_framework/<name>
	//   - new Worker(".../main.classic.js")    -> the worker script folder's _framework/<name>
	// No withResourceLoader re-rooting is needed: the bundle reuses the real _framework assets
	// as-is (nothing is emitted or renamed), so the default URIs are already correct.
	const isServiceWorkerScope = globalThis.constructor?.name === 'ServiceWorkerGlobalScope';

	// In a ServiceWorker, serve the runtime's own files from Cache Storage when the app cached them (an offline PWA):
	// a ServiceWorker's fetches never pass through its own fetch handler, so without this a worker that the browser
	// restarts while offline cannot load .Net at all - and every request it holds (the page's navigation too) waits.
	// JS modules keep the default path (.Net expects a URL for those, not a Response); everything else - assemblies,
	// dotnet.native.wasm, ICU data, ... - is matched in the caches first, then fetched.
	function cacheFirstResourceLoader(type, name, defaultUri, integrity, behavior) {
	    if (type === 'dotnetjs' || String(behavior || '').indexOf('js-module') === 0) return undefined;
	    return caches.match(defaultUri, { ignoreSearch: true })
	        .then(function (cached) { return cached || fetch(defaultUri, integrity ? { integrity: integrity } : undefined); });
	}

	async function boot() {
	    let builder = ft.withApplicationArguments('start');
	    if (isServiceWorkerScope && globalThis.caches) builder = builder.withResourceLoader(cacheFirstResourceLoader);
	    let runtime;
	    try {
	        // The app's hook runs in EVERY scope this bundle boots in (window, dedicated/shared/service worker) and last,
	        // so a resource loader it installs replaces the ServiceWorker cache-first one above. It may return a new
	        // builder (or a promise of one); returning nothing keeps the builder it was given.
	        if (typeof configureBoot === 'function') ;
	        runtime = await builder.create();
	    } catch (err) {
	        if (isServiceWorkerScope && globalThis.ReleaseMissedServiceWorkerEvents) globalThis.ReleaseMissedServiceWorkerEvents(err);
	        throw err;
	    }

	    // Dispatch the managed entry point (Program.cs). It runs until Exit(), so
	    // runMain() may never resolve - do NOT await it for readiness, just surface a
	    // startup error if one is thrown.
	    Promise.resolve().then(() => runtime.runMain()).catch(err => console.error('SpawnJS runMain error:', err));
	    return runtime;
	}

	// Auto-boot on include so a plain <script> / importScripts / import "just works".
	// Nothing is exposed on globalThis by the loader: each bundle is its own closure,
	// so multiple SpawnJS apps on one page/worker stay isolated. (The event-holder
	// intentionally uses globalThis in ServiceWorker/SharedWorker scopes only, where a
	// scope is single-app by nature - that is the fixed .Net drain contract.)
	//
	// No ad-hoc ServiceWorker install/waitUntil keep-alive here: in a ServiceWorker the
	// event-holder captured `install` at top-level sync eval and holds it via
	// e.waitUntil(promise), keeping the SW alive through the entire async boot until the
	// .Net side's ServiceWorkerEventHandler drains and resolves it.
	boot();

})();
