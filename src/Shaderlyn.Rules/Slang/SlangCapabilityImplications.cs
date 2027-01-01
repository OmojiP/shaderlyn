using System.Collections.Frozen;
using System.Collections.Immutable;
using Shaderlyn.CFamily.Syntax;

namespace Shaderlyn.Rules.Slang;

/// <summary><c>[require(…)]</c> に書いた名前に含まれる、SPIR-V の機能 (<c>spv…</c>・<c>SPV_…</c>)。</summary>
/// <remarks>slangc 2026.19 で、機能を必要とする関数を <c>[require(spirv, 名前)]</c> の関数から呼び出して確認した一覧。</remarks>
internal static class SlangCapabilityImplications
{
    // 名前の並び = 含まれる機能の並び。
    private static readonly FrozenDictionary<string, string[]> Implied = """
        GL_ARB_derivative_control = spvDerivativeControl;
        GL_ARB_fragment_shader_interlock fragmentshaderinterlock = SPV_EXT_fragment_shader_interlock spvFragmentShaderPixelInterlockEXT;
        GL_ARB_shader_clock64 GL_ARB_shader_clock GL_EXT_shader_realtime_clock shaderclock = SPV_KHR_shader_clock spvShaderClockKHR;
        GL_ARB_shader_image_size GL_ARB_shader_texture_image_samples GL_ARB_texture_query_levels GL_EXT_texture_query_lod image_samples image_size
          texture_querylevels texture_querylod texture_size = spvImageQuery;
        GL_ARB_sparse_texture GL_ARB_sparse_texture2 GL_ARB_sparse_texture_clamp texture_sm_4_1_clamp_fragment = spvSparseResidency;
        GL_ARB_texture_gather image_loadstore texture_gather = spvImageGatherExtended;
        GL_EXT_buffer_reference bufferreference bufferreference_int64 = SPV_EXT_physical_storage_buffer;
        GL_EXT_debug_printf breakpoint printf = SPV_KHR_non_semantic_info;
        GL_EXT_demote_to_helper_invocation helper_lane spvDemoteToHelperInvocation = SPV_EXT_demote_to_helper_invocation spvDemoteToHelperInvocationEXT;
        GL_EXT_device_group = SPV_KHR_device_group spvDeviceGroup;
        GL_EXT_fragment_shader_barycentric GL_NV_fragment_shader_barycentric fragmentshaderbarycentric getattributeatvertex =
          SPV_KHR_fragment_shader_barycentric spvFragmentBarycentricKHR;
        GL_EXT_maximal_reconvergence = SPV_KHR_maximal_reconvergence spvMaximalReconvergenceKHR;
        GL_EXT_mesh_shader amplification_mesh amplification mesh meshshading task = SPV_EXT_mesh_shader spvMeshShadingEXT;
        GL_EXT_nonuniform_qualifier spvShaderNonUniform = SPV_EXT_descriptor_indexing spvShaderNonUniformEXT;
        GL_EXT_ray_query rayquery = SPV_KHR_ray_query spvRayQueryKHR;
        GL_EXT_ray_tracing GL_NV_ray_tracing anyhit anyhit_closesthit_intersection anyhit_closesthit anyhit_closesthit_intersection_miss anyhit_intersection
          callable closesthit intersection miss raygen raygen_closesthit_miss raygen_closesthit_miss_callable raygeneration raytracing_allstages raytracing
          raytracing_anyhit raytracing_anyhit_closesthit raytracing_anyhit_closesthit_intersection raytracing_anyhit_closesthit_intersection_miss
          raytracing_intersection raytracing_lss raytracing_lss_ho raytracing_object_space_ray raytracing_raygen_closesthit_miss
          raytracing_raygen_closesthit_miss_callable raytracing_stages = SPV_KHR_ray_tracing spvRayTracingKHR;
        GL_EXT_ray_tracing_position_fetch = SPV_KHR_ray_query SPV_KHR_ray_tracing SPV_KHR_ray_tracing_position_fetch spvRayQueryKHR
          spvRayQueryPositionFetchKHR spvRayTracingKHR spvRayTracingPositionFetchKHR;
        GL_EXT_ray_tracing_position_fetch_ray_query rayquery_position = SPV_KHR_ray_query SPV_KHR_ray_tracing_position_fetch spvRayQueryKHR
          spvRayQueryPositionFetchKHR;
        GL_EXT_ray_tracing_position_fetch_ray_tracing raytracing_position = SPV_KHR_ray_tracing SPV_KHR_ray_tracing_position_fetch spvRayTracingKHR
          spvRayTracingPositionFetchKHR;
        GL_EXT_shader_abort abort = SPV_KHR_abort spvAbort;
        GL_EXT_shader_atomic_float atomic_glsl_float1 atomic_glsl_hlsl_nvapi_cuda_metal_float1 atomicfloat = SPV_EXT_shader_atomic_float_add
          SPV_EXT_shader_atomic_float_min_max spvAtomicFloat32AddEXT spvAtomicFloat32MinMaxEXT;
        GL_EXT_shader_atomic_float2 atomic_glsl_float2 atomicfloat2 = SPV_EXT_shader_atomic_float16_add SPV_EXT_shader_atomic_float_add
          SPV_EXT_shader_atomic_float_min_max spvAtomicFloat16AddEXT spvAtomicFloat16MinMaxEXT spvAtomicFloat32AddEXT spvAtomicFloat32MinMaxEXT;
        GL_EXT_shader_atomic_float_min_max = SPV_EXT_shader_atomic_float_min_max spvAtomicFloat16MinMaxEXT spvAtomicFloat32MinMaxEXT;
        GL_EXT_shader_atomic_int64 atomic64 atomic_glsl_hlsl_cuda9_int64 atomic_glsl_hlsl_nvapi_cuda5_int64 atomic_glsl_hlsl_nvapi_cuda6_int64
          atomic_glsl_hlsl_nvapi_cuda9_int64 atomic_glsl_int64 = spvInt64Atomics;
        GL_EXT_shader_invocation_reorder = SPV_EXT_shader_invocation_reorder SPV_KHR_physical_storage_buffer SPV_KHR_ray_tracing spvShaderInvocationReorderEXT;
        GL_EXT_shader_invocation_reorder_motion = SPV_EXT_shader_invocation_reorder SPV_KHR_physical_storage_buffer SPV_KHR_ray_tracing
          SPV_NV_ray_tracing_motion_blur spvRayTracingMotionBlurNV spvShaderInvocationReorderEXT spvShaderInvocationReorderMotionEXT;
        GL_EXT_shader_quad_control = SPV_KHR_quad_control spvQuadControlKHR;
        GL_KHR_shader_subgroup_arithmetic subgroup_arithmetic = spvGroupNonUniformArithmetic;
        GL_KHR_shader_subgroup_ballot subgroup_ballot_activemask subgroup_ballot = spvGroupNonUniformBallot;
        GL_KHR_shader_subgroup_basic subgroup_basic subgroup_workgroup_index = spvGroupNonUniform;
        GL_KHR_shader_subgroup_clustered subgroup_clustered = spvGroupNonUniformClustered;
        GL_KHR_shader_subgroup_quad subgroup_quad = spvGroupNonUniformQuad;
        GL_KHR_shader_subgroup_rotate subgroup_rotate = spvGroupNonUniformRotateKHR;
        GL_KHR_shader_subgroup_shuffle subgroup_shuffle = spvGroupNonUniformShuffle;
        GL_KHR_shader_subgroup_shuffle_relative subgroup_shufflerelative = spvGroupNonUniformShuffleRelative;
        GL_KHR_shader_subgroup_vote shaderinvocationgroup subgroup_vote = spvGroupNonUniformVote;
        GL_NV_cluster_acceleration_structure = SPV_NV_cluster_acceleration_structure spvRayTracingClusterAccelerationStructureNV;
        GL_NV_compute_shader_derivatives = SPV_KHR_compute_shader_derivatives SPV_NV_compute_shader_derivatives;
        GL_NV_cooperative_vector = SPV_EXT_replicated_composites SPV_KHR_vulkan_memory_model SPV_NV_cooperative_vector spvCooperativeVectorNV
          spvCooperativeVectorTrainingNV;
        GL_NV_ray_tracing_motion_blur motionblur_nv = SPV_NV_ray_tracing_motion_blur spvRayTracingMotionBlurNV;
        GL_NV_shader_invocation_reorder = SPV_EXT_shader_invocation_reorder SPV_KHR_physical_storage_buffer SPV_KHR_ray_tracing
          SPV_NV_shader_invocation_reorder spvShaderInvocationReorderEXT spvShaderInvocationReorderNV;
        GL_NV_shader_invocation_reorder_motion = SPV_EXT_shader_invocation_reorder SPV_KHR_physical_storage_buffer SPV_KHR_ray_tracing
          SPV_NV_ray_tracing_motion_blur SPV_NV_shader_invocation_reorder spvRayTracingMotionBlurNV spvShaderInvocationReorderEXT
          spvShaderInvocationReorderMotionEXT spvShaderInvocationReorderMotionNV spvShaderInvocationReorderNV;
        GL_NV_shader_subgroup_partitioned = SPV_NV_shader_subgroup_partitioned spvGroupNonUniformPartitionedNV;
        GL_NV_shader_texture_footprint = SPV_NV_shader_image_footprint spvImageFootprintNV;
        SPV_EXT_shader_atomic_float16_add spvAtomicFloat32AddEXT spvAtomicFloat64AddEXT = SPV_EXT_shader_atomic_float_add;
        SPV_EXT_shader_invocation_reorder = SPV_KHR_physical_storage_buffer SPV_KHR_ray_tracing;
        SPV_KHR_compute_shader_derivatives = SPV_NV_compute_shader_derivatives;
        SPV_KHR_cooperative_matrix = SPV_EXT_physical_storage_buffer SPV_KHR_vulkan_memory_model;
        SPV_NV_compute_shader_derivatives = SPV_KHR_compute_shader_derivatives;
        SPV_NV_cooperative_matrix2 = SPV_EXT_physical_storage_buffer SPV_KHR_cooperative_matrix SPV_KHR_vulkan_memory_model SPV_NV_tensor_addressing;
        SPV_NV_cooperative_vector = SPV_EXT_replicated_composites SPV_KHR_vulkan_memory_model;
        SPV_NV_shader_invocation_reorder spvShaderInvocationReorderEXT = SPV_EXT_shader_invocation_reorder SPV_KHR_physical_storage_buffer SPV_KHR_ray_tracing;
        all = SPV_EXT_descriptor_indexing SPV_EXT_fragment_fully_covered SPV_EXT_fragment_shader_interlock SPV_EXT_mesh_shader SPV_EXT_physical_storage_buffer
          SPV_EXT_shader_invocation_reorder SPV_GOOGLE_user_type SPV_KHR_fragment_shader_barycentric SPV_KHR_non_semantic_info SPV_KHR_physical_storage_buffer
          SPV_KHR_ray_query SPV_KHR_ray_tracing SPV_KHR_ray_tracing_position_fetch SPV_KHR_shader_clock SPV_NV_ray_tracing_motion_blur
          SPV_NV_shader_image_footprint SPV_NV_shader_subgroup_partitioned spvDerivativeControl spvFragmentBarycentricKHR spvFragmentFullyCoveredEXT
          spvFragmentShaderPixelInterlockEXT spvGroupNonUniform spvGroupNonUniformArithmetic spvGroupNonUniformBallot spvGroupNonUniformPartitionedNV
          spvGroupNonUniformQuad spvGroupNonUniformShuffle spvGroupNonUniformVote spvImageFootprintNV spvImageGatherExtended spvImageQuery spvMeshShadingEXT
          spvMinLod spvRayQueryKHR spvRayQueryPositionFetchKHR spvRayTracingKHR spvRayTracingMotionBlurNV spvRayTracingPositionFetchKHR spvShaderClockKHR
          spvShaderInvocationReorderEXT spvShaderInvocationReorderMotionEXT spvShaderNonUniformEXT spvSparseResidency;
        cooperative_matrix cooperative_matrix_spirv = SPV_EXT_physical_storage_buffer SPV_KHR_cooperative_matrix SPV_KHR_vulkan_memory_model
          spvCooperativeMatrixKHR;
        cooperative_matrix_2 = SPV_EXT_physical_storage_buffer SPV_KHR_cooperative_matrix SPV_KHR_vulkan_memory_model SPV_NV_cooperative_matrix2
          SPV_NV_tensor_addressing spvCooperativeMatrixBlockLoadsNV spvCooperativeMatrixConversionsNV spvCooperativeMatrixKHR
          spvCooperativeMatrixPerElementOperationsNV spvCooperativeMatrixReductionsNV spvCooperativeMatrixTensorAddressingNV spvTensorAddressingNV;
        cooperative_matrix_block_load = SPV_EXT_physical_storage_buffer SPV_KHR_cooperative_matrix SPV_KHR_vulkan_memory_model SPV_NV_cooperative_matrix2
          SPV_NV_tensor_addressing spvCooperativeMatrixBlockLoadsNV;
        cooperative_matrix_conversion = SPV_EXT_physical_storage_buffer SPV_KHR_cooperative_matrix SPV_KHR_vulkan_memory_model SPV_NV_cooperative_matrix2
          SPV_NV_tensor_addressing spvCooperativeMatrixConversionsNV;
        cooperative_matrix_map_element = SPV_EXT_physical_storage_buffer SPV_KHR_cooperative_matrix SPV_KHR_vulkan_memory_model SPV_NV_cooperative_matrix2
          SPV_NV_tensor_addressing spvCooperativeMatrixPerElementOperationsNV;
        cooperative_matrix_reduction = SPV_EXT_physical_storage_buffer SPV_KHR_cooperative_matrix SPV_KHR_vulkan_memory_model SPV_NV_cooperative_matrix2
          SPV_NV_tensor_addressing spvCooperativeMatrixReductionsNV;
        cooperative_matrix_tensor_addressing = SPV_EXT_physical_storage_buffer SPV_KHR_cooperative_matrix SPV_KHR_vulkan_memory_model
          SPV_NV_cooperative_matrix2 SPV_NV_tensor_addressing spvCooperativeMatrixTensorAddressingNV;
        cooperative_vector = SPV_EXT_replicated_composites SPV_KHR_vulkan_memory_model SPV_NV_cooperative_vector spvCooperativeVectorNV;
        cooperative_vector_training = SPV_EXT_replicated_composites SPV_KHR_vulkan_memory_model SPV_NV_cooperative_vector spvCooperativeVectorTrainingNV;
        cuda_sm_2_0 cuda_sm_3_0 cuda_sm_3_5 cuda_sm_4_0 cuda_sm_5_0 sm_4_0 = SPV_GOOGLE_user_type SPV_KHR_non_semantic_info spvImageQuery spvMinLod
          spvSparseResidency;
        cuda_sm_7_0 cuda_sm_6_0 cuda_sm_8_0 cuda_sm_8_9 sm_4_1 = SPV_GOOGLE_user_type SPV_KHR_non_semantic_info spvImageGatherExtended spvImageQuery spvMinLod
          spvSparseResidency;
        cuda_sm_9_0 sm_5_0 = SPV_EXT_fragment_fully_covered SPV_GOOGLE_user_type SPV_KHR_non_semantic_info spvDerivativeControl spvFragmentFullyCoveredEXT
          spvImageGatherExtended spvImageQuery spvMinLod spvSparseResidency;
        mem_model vk_mem_model = SPV_KHR_vulkan_memory_model spvVulkanMemoryModelDeviceScopeKHR spvVulkanMemoryModelKHR;
        nonuniformqualifier sm_5_1 = SPV_EXT_descriptor_indexing SPV_EXT_fragment_fully_covered SPV_GOOGLE_user_type SPV_KHR_non_semantic_info
          spvDerivativeControl spvFragmentFullyCoveredEXT spvImageGatherExtended spvImageQuery spvMinLod spvShaderNonUniformEXT spvSparseResidency;
        quad_control = SPV_KHR_maximal_reconvergence SPV_KHR_quad_control spvGroupNonUniformVote spvMaximalReconvergenceKHR spvQuadControlKHR;
        rayquery_lss_nv = SPV_KHR_ray_query SPV_NV_linear_swept_spheres spvRayQueryKHR spvRayTracingLinearSweptSpheresGeometryNV;
        rayquery_sphere_nv = SPV_KHR_ray_query SPV_NV_linear_swept_spheres spvRayQueryKHR spvRayTracingSpheresGeometryNV;
        raytracing_motionblur raytracing_motionblur_anyhit_closesthit_intersection_miss raytracing_motionblur_raygen_closesthit_miss = SPV_KHR_ray_tracing
          SPV_NV_ray_tracing_motion_blur spvRayTracingKHR spvRayTracingMotionBlurNV;
        ser ser_any_closesthit_intersection_miss ser_anyhit_closesthit ser_anyhit_closesthit_intersection ser_raygen ser_raygen_closesthit_miss =
          SPV_EXT_shader_invocation_reorder SPV_KHR_physical_storage_buffer SPV_KHR_ray_tracing spvRayTracingKHR spvShaderInvocationReorderEXT;
        ser_motion_raygen ser_motion ser_motion_raygen_closesthit_miss = SPV_EXT_shader_invocation_reorder SPV_KHR_physical_storage_buffer SPV_KHR_ray_tracing
          SPV_NV_ray_tracing_motion_blur spvRayTracingKHR spvRayTracingMotionBlurNV spvShaderInvocationReorderEXT spvShaderInvocationReorderMotionEXT;
        ser_nv ser_nv_raygen ser_nv_raygen_closesthit_miss = SPV_EXT_shader_invocation_reorder SPV_KHR_physical_storage_buffer SPV_KHR_ray_tracing
          SPV_NV_shader_invocation_reorder spvRayTracingKHR spvShaderInvocationReorderEXT spvShaderInvocationReorderNV;
        ser_nv_motion ser_nv_motion_raygen_closesthit_miss = SPV_EXT_shader_invocation_reorder SPV_KHR_physical_storage_buffer SPV_KHR_ray_tracing
          SPV_NV_ray_tracing_motion_blur SPV_NV_shader_invocation_reorder spvRayTracingKHR spvRayTracingMotionBlurNV spvShaderInvocationReorderEXT
          spvShaderInvocationReorderMotionEXT spvShaderInvocationReorderMotionNV spvShaderInvocationReorderNV;
        ser_position_raygen_closesthit_miss = SPV_EXT_shader_invocation_reorder SPV_KHR_physical_storage_buffer SPV_KHR_ray_tracing
          SPV_KHR_ray_tracing_position_fetch spvRayTracingKHR spvRayTracingPositionFetchKHR spvShaderInvocationReorderEXT;
        sm_6_0 = SPV_EXT_descriptor_indexing SPV_EXT_fragment_fully_covered SPV_GOOGLE_user_type SPV_KHR_non_semantic_info spvDerivativeControl
          spvFragmentFullyCoveredEXT spvGroupNonUniform spvGroupNonUniformArithmetic spvGroupNonUniformBallot spvGroupNonUniformQuad spvGroupNonUniformShuffle
          spvGroupNonUniformVote spvImageGatherExtended spvImageQuery spvMinLod spvShaderNonUniformEXT spvSparseResidency;
        sm_6_1 sm_6_2 = SPV_EXT_descriptor_indexing SPV_EXT_fragment_fully_covered SPV_GOOGLE_user_type SPV_KHR_fragment_shader_barycentric
          SPV_KHR_non_semantic_info spvDerivativeControl spvFragmentBarycentricKHR spvFragmentFullyCoveredEXT spvGroupNonUniform spvGroupNonUniformArithmetic
          spvGroupNonUniformBallot spvGroupNonUniformQuad spvGroupNonUniformShuffle spvGroupNonUniformVote spvImageGatherExtended spvImageQuery spvMinLod
          spvShaderNonUniformEXT spvSparseResidency;
        sm_6_10 sm_6_8 sm_6_9 = SPV_EXT_descriptor_indexing SPV_EXT_fragment_fully_covered SPV_EXT_mesh_shader SPV_EXT_physical_storage_buffer
          SPV_GOOGLE_user_type SPV_KHR_fragment_shader_barycentric SPV_KHR_non_semantic_info SPV_KHR_ray_query SPV_KHR_ray_tracing
          SPV_KHR_ray_tracing_position_fetch spvDerivativeControl spvFragmentBarycentricKHR spvFragmentFullyCoveredEXT spvGroupNonUniform
          spvGroupNonUniformArithmetic spvGroupNonUniformBallot spvGroupNonUniformQuad spvGroupNonUniformShuffle spvGroupNonUniformVote spvImageGatherExtended
          spvImageQuery spvMeshShadingEXT spvMinLod spvRayQueryKHR spvRayQueryPositionFetchKHR spvRayTracingKHR spvRayTracingPositionFetchKHR
          spvShaderNonUniformEXT spvSparseResidency;
        sm_6_10_version sm_6_8_version sm_6_9_version spirv_1_5 = SPV_EXT_descriptor_indexing SPV_EXT_physical_storage_buffer spvShaderNonUniformEXT;
        sm_6_3 sm_6_4 = SPV_EXT_descriptor_indexing SPV_EXT_fragment_fully_covered SPV_GOOGLE_user_type SPV_KHR_fragment_shader_barycentric
          SPV_KHR_non_semantic_info SPV_KHR_ray_tracing SPV_KHR_ray_tracing_position_fetch spvDerivativeControl spvFragmentBarycentricKHR
          spvFragmentFullyCoveredEXT spvGroupNonUniform spvGroupNonUniformArithmetic spvGroupNonUniformBallot spvGroupNonUniformQuad spvGroupNonUniformShuffle
          spvGroupNonUniformVote spvImageGatherExtended spvImageQuery spvMinLod spvRayTracingKHR spvRayTracingPositionFetchKHR spvShaderNonUniformEXT
          spvSparseResidency;
        sm_6_5 sm_6_6 sm_6_7 = SPV_EXT_descriptor_indexing SPV_EXT_fragment_fully_covered SPV_EXT_mesh_shader SPV_GOOGLE_user_type
          SPV_KHR_fragment_shader_barycentric SPV_KHR_non_semantic_info SPV_KHR_ray_query SPV_KHR_ray_tracing SPV_KHR_ray_tracing_position_fetch
          spvDerivativeControl spvFragmentBarycentricKHR spvFragmentFullyCoveredEXT spvGroupNonUniform spvGroupNonUniformArithmetic spvGroupNonUniformBallot
          spvGroupNonUniformQuad spvGroupNonUniformShuffle spvGroupNonUniformVote spvImageGatherExtended spvImageQuery spvMeshShadingEXT spvMinLod
          spvRayQueryKHR spvRayQueryPositionFetchKHR spvRayTracingKHR spvRayTracingPositionFetchKHR spvShaderNonUniformEXT spvSparseResidency;
        spirv_1_6 = SPV_EXT_demote_to_helper_invocation SPV_EXT_descriptor_indexing SPV_EXT_physical_storage_buffer SPV_KHR_non_semantic_info
          spvDemoteToHelperInvocationEXT spvShaderNonUniformEXT;
        spvAbort = SPV_KHR_abort;
        spvAtomicFloat16AddEXT = SPV_EXT_shader_atomic_float16_add SPV_EXT_shader_atomic_float_add;
        spvAtomicFloat16MinMaxEXT spvAtomicFloat32MinMaxEXT spvAtomicFloat64MinMaxEXT = SPV_EXT_shader_atomic_float_min_max;
        spvBFloat16KHR = SPV_KHR_bfloat16;
        spvBindlessTextureNV = SPV_NV_bindless_texture;
        spvCooperativeMatrixBlockLoadsNV spvCooperativeMatrixConversionsNV spvCooperativeMatrixReductionsNV spvCooperativeMatrixPerElementOperationsNV
          spvCooperativeMatrixTensorAddressingNV = SPV_EXT_physical_storage_buffer SPV_KHR_cooperative_matrix SPV_KHR_vulkan_memory_model
          SPV_NV_cooperative_matrix2 SPV_NV_tensor_addressing;
        spvCooperativeMatrixKHR = SPV_EXT_physical_storage_buffer SPV_KHR_cooperative_matrix SPV_KHR_vulkan_memory_model;
        spvCooperativeVectorNV spvCooperativeVectorTrainingNV = SPV_EXT_replicated_composites SPV_KHR_vulkan_memory_model SPV_NV_cooperative_vector;
        spvDemoteToHelperInvocationEXT = SPV_EXT_demote_to_helper_invocation;
        spvDescriptorHeapEXT = SPV_EXT_descriptor_heap SPV_KHR_untyped_pointers;
        spvDeviceGroup = SPV_KHR_device_group;
        spvFloat8EXT = SPV_EXT_float8;
        spvFragmentBarycentricKHR = SPV_KHR_fragment_shader_barycentric;
        spvFragmentFullyCoveredEXT = SPV_EXT_fragment_fully_covered;
        spvFragmentShaderPixelInterlockEXT = SPV_EXT_fragment_shader_interlock;
        spvGroupNonUniformPartitionedNV = SPV_NV_shader_subgroup_partitioned;
        spvImageFootprintNV = SPV_NV_shader_image_footprint;
        spvMaximalReconvergenceKHR = SPV_KHR_maximal_reconvergence;
        spvMeshShadingEXT = SPV_EXT_mesh_shader;
        spvQuadControlKHR = SPV_KHR_quad_control;
        spvRayQueryKHR = SPV_KHR_ray_query;
        spvRayQueryPositionFetchKHR = SPV_KHR_ray_query SPV_KHR_ray_tracing_position_fetch spvRayQueryKHR;
        spvRayTracingClusterAccelerationStructureNV = SPV_NV_cluster_acceleration_structure;
        spvRayTracingKHR = SPV_KHR_ray_tracing;
        spvRayTracingLinearSweptSpheresGeometryNV spvRayTracingSpheresGeometryNV = SPV_NV_linear_swept_spheres;
        spvRayTracingMotionBlurNV = SPV_NV_ray_tracing_motion_blur;
        spvRayTracingPositionFetchKHR = SPV_KHR_ray_tracing SPV_KHR_ray_tracing_position_fetch spvRayTracingKHR;
        spvReplicatedCompositesEXT = SPV_EXT_replicated_composites;
        spvShader64BitIndexingEXT = SPV_EXT_shader_64bit_indexing;
        spvShaderClockKHR = SPV_KHR_shader_clock;
        spvShaderInvocationReorderMotionEXT = SPV_EXT_shader_invocation_reorder SPV_KHR_physical_storage_buffer SPV_KHR_ray_tracing
          SPV_NV_ray_tracing_motion_blur spvRayTracingMotionBlurNV spvShaderInvocationReorderEXT;
        spvShaderInvocationReorderMotionNV = SPV_EXT_shader_invocation_reorder SPV_KHR_physical_storage_buffer SPV_KHR_ray_tracing
          SPV_NV_ray_tracing_motion_blur SPV_NV_shader_invocation_reorder spvRayTracingMotionBlurNV spvShaderInvocationReorderEXT
          spvShaderInvocationReorderMotionEXT spvShaderInvocationReorderNV;
        spvShaderInvocationReorderNV = SPV_EXT_shader_invocation_reorder SPV_KHR_physical_storage_buffer SPV_KHR_ray_tracing SPV_NV_shader_invocation_reorder
          spvShaderInvocationReorderEXT;
        spvShaderNonUniformEXT = SPV_EXT_descriptor_indexing;
        spvTensorAddressingNV = SPV_NV_tensor_addressing;
        spvVulkanMemoryModelDeviceScopeKHR spvVulkanMemoryModelKHR = SPV_KHR_vulkan_memory_model;
        subgroup_basic_ballot = spvGroupNonUniform spvGroupNonUniformBallot;
        subgroup_partitioned = SPV_NV_shader_subgroup_partitioned spvGroupNonUniformArithmetic spvGroupNonUniformBallot spvGroupNonUniformPartitionedNV;
        tensor_addressing = SPV_NV_tensor_addressing spvTensorAddressingNV;
        texturefootprint = SPV_NV_shader_image_footprint spvDerivativeControl spvImageFootprintNV spvImageGatherExtended spvImageQuery;
        texturefootprintclamp = SPV_NV_shader_image_footprint spvDerivativeControl spvImageFootprintNV spvImageGatherExtended spvImageQuery spvSparseResidency;
        """.Split(';', StringSplitOptions.RemoveEmptyEntries)
        .Select(row => row.Split('='))
        .Where(row => row.Length == 2)
        .SelectMany(row => Words(row[0]).Select(name => (name, Words(row[1]))))
        .ToFrozenDictionary(p => p.name, p => p.Item2, StringComparer.Ordinal);

    /// <summary>使用する側の指定に含まれない、使用される側に必要な SPIR-V の機能。含まれるかを特定できない場合は <see langword="null"/>。</summary>
    /// <param name="user">呼び出す関数の属性。</param>
    /// <param name="used">呼び出される関数の属性。</param>
    public static string? Missing(ImmutableArray<AttributeSyntax> user, ImmutableArray<AttributeSyntax> used)
    {
        if (NamesOf(user) is not { } declared || NamesOf(used) is not { } required || !declared.Any(n => n.StartsWith("spirv", StringComparison.Ordinal) || IsSpirv(n)))
        {
            return null;
        }

        HashSet<string> allowed = [.. declared.SelectMany(All)];
        return required.SelectMany(All).FirstOrDefault(n => IsSpirv(n) && !allowed.Contains(n));
    }

    /// <summary>どちらも SPIR-V の機能で、一方が他方を含まないか。</summary>
    public static bool AreIndependent(string left, string right)
        => IsSpirv(left) && IsSpirv(right) && SlangCapabilityNames.IsKnown(left) && SlangCapabilityNames.IsKnown(right) && !All(left).Contains(right) && !All(right).Contains(left);

    private static IEnumerable<string> All(string name) => Implied.TryGetValue(name, out string[]? implied) ? implied.Prepend(name) : [name];

    private static bool IsSpirv(string name) => name.StartsWith("spv", StringComparison.Ordinal) || name.StartsWith("SPV_", StringComparison.Ordinal);

    /// <summary>1 つだけ書いた <c>[require(…)]</c> の名前。知らない名前がある場合は <see langword="null"/>。</summary>
    private static string[]? NamesOf(ImmutableArray<AttributeSyntax> attributes)
        => attributes.Where(a => a.Name == "require").ToArray() is [var require]
           && require.ArgumentTokens.Where(t => t.Kind != ShaderSyntaxKind.CommaToken).Select(t => t.Text).ToArray() is var names && names.All(SlangCapabilityNames.IsKnown)
            ? names
            : null;

    private static string[] Words(string text) => text.Split((char[])[' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
}
