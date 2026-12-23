// HEADER: Description = "Kenshi static and skinned objects";
//
// Kenshi's object shader multiplies the diffuse texture by the vertex colour: many props
// share a light grey atlas (props_atlas_*) and get their actual colour from the vertices.

#include "sbox/pass.slangh"
#include "sbox/common_features.slangh"
Feature( F_ALPHA_TEST, 0..1, "Transparency" );
Mode( Forward );
Mode( Depth, S_MODE_DEPTH );
#define CUSTOM_MATERIAL_INPUTS
StaticCombo( S_RENDER_BACKFACES, F_RENDER_BACKFACES, Sys( ALL ) );
#include "sbox/shared.slangh"

struct VertexInput
{
	#include "sbox/common_vertex_input.slangh"
};

struct PixelInput
{
	#include "sbox/common_pixel_input.slangh"
};

#if ( PROGRAM == VFX_PROGRAM_VS )
#include "sbox/vertex.slangh"

[shader( "vertex" )] PixelInput MainVs( VertexInput v )
{
	PixelInput i = ProcessVertex( v );
	return FinalizeVertex( i );
}
#endif

#if ( PROGRAM == VFX_PROGRAM_PS )
StaticCombo( S_ALPHA_TEST, F_ALPHA_TEST, Sys( ALL ) );
#include "sbox/pixel.slangh"
BoolAttribute( renderbackfaces, F_RENDER_BACKFACES != 0 );
BoolAttribute( alphatest, S_ALPHA_TEST != 0 );

SamplerState g_sWrap < Filter( ANISO ); AddressU( WRAP ); AddressV( WRAP ); >;

CreateInputTexture2D( ColorMap, Srgb, 8, "None", "_color", ",0/,0/0", Default4( 1, 1, 1, 1 ) );
CreateInputTexture2D( NormalMap, Linear, 8, "None", "_normal", ",0/,0/0", Default4( 0.5, 0.5, 1, 1 ) );
Texture2D g_tColor < Channel( RGBA, Box( ColorMap ), Srgb ); OutputFormat( DXT5 ); SrgbRead( true ); >;
Texture2D g_tNormal < Channel( RGBA, Box( NormalMap ), Linear ); OutputFormat( DXT5 ); SrgbRead( false ); >;

float g_flVertexColor < Default( 1 ); Range( 0, 1 ); >;
float g_flRoughness < Default( 0.85 ); Range( 0, 1 ); >;
// 1 when the normal map keeps X in alpha and Y in green, with grey RGB (Kenshi's creatures and characters).
float g_flNormalSwizzle < Default( 0 ); Range( 0, 1 ); >;
// Hair textures are masks that pack several styles: each style reads its shade and its coverage from channels
// of its own, and is coloured by the character's hair colour.
float g_flHairMask < Default( 0 ); Range( 0, 1 ); >;
float4 g_vHairShade < Default4( 1, 0, 0, 0 ); >;
float4 g_vHairCover < Default4( 0, 1, 0, 0 ); >;
float g_flHairCut < Default( 0.5 ); Range( 0, 1 ); >;
float3 g_vHairColor < Attribute( "HairColor" ); Default3( 0.16, 0.11, 0.07 ); UiType( Color ); >;

// Le visage (tuile de tête des corps) : Kenshi y peint les cheveux courts du crâne et la base de la barbe,
// des masques au même format que les cheveux (ombre en rouge, couverture en vert), fournis par personnage.
float g_flHeadTile < Default( 0 ); Range( 0, 1 ); >;
Texture2D g_tScalp < Attribute( "ScalpMask" ); SrgbRead( false ); >;
Texture2D g_tBeardBase < Attribute( "BeardMask" ); SrgbRead( false ); >;
float g_flScalp < Attribute( "ScalpStrength" ); Default( 0 ); >;
float g_flBeardBase < Attribute( "BeardStrength" ); Default( 0 ); >;
// Ghostly look (0 to 1), set per object: a character hidden from the other players, as seen by those allowed to.
float g_flGhost < Attribute( "Ghost" ); Default( 0 ); >;
// g_flAlphaTestReference comes from sbox/pixel_states.slangh.

[shader( "pixel" )] float4 MainPs( PixelInput i, bool isFrontFace : SV_IsFrontFace ) : SV_Target0
{
	// Face arrière (modèles dessinés des deux côtés) : la normale pointe vers la caméra,
	// pour qu'un mur vu de l'intérieur soit éclairé de ce côté-là.
	if ( !isFrontFace ) i.vNormalWs = -i.vNormalWs;

	float2 uv = i.vTextureCoords.xy;
	float4 color = g_tColor.Sample( g_sWrap, uv );

	if ( g_flHairMask > 0.5 )
	{
		// The texture is read as sRGB: undo it, coverage is a plain mask.
		float cover = dot( float4( pow( saturate( color.rgb ), 1.0 / 2.2 ), color.a ), g_vHairCover );
		color = float4( g_vHairColor * ( 0.35 + 1.3 * dot( color, g_vHairShade ) ), cover );
	}

	if ( g_flHeadTile > 0.5 )
	{
		if ( g_flScalp > 0 )
		{
			float4 scalp = g_tScalp.Sample( g_sWrap, uv );
			color.rgb = lerp( color.rgb, g_vHairColor * ( 0.35 + 1.3 * scalp.r ), saturate( scalp.g * g_flScalp ) );
		}
		if ( g_flBeardBase > 0 )
		{
			float4 beard = g_tBeardBase.Sample( g_sWrap, uv );
			color.rgb = lerp( color.rgb, g_vHairColor * ( 0.35 + 1.3 * beard.r ), saturate( beard.g * g_flBeardBase ) );
		}
	}

	#if S_ALPHA_TEST
		// Each hair style has its own cut, kept low so thin strands don't vanish with distance.
		clip( color.a - ( g_flHairMask > 0.5 ? min( g_flHairCut, 0.4 ) : g_flAlphaTestReference ) );
	#endif

	float3 tint = lerp( float3( 1, 1, 1 ), i.vVertexColor.rgb, g_flVertexColor );
	float4 normalMap = g_tNormal.Sample( g_sWrap, uv );
	float3 tangentNormal;
	if ( g_flNormalSwizzle > 0.5 )
	{
		tangentNormal.xy = float2( normalMap.a, normalMap.g ) * 2 - 1;
		tangentNormal.z = sqrt( saturate( 1 - dot( tangentNormal.xy, tangentNormal.xy ) ) );
	}
	else
	{
		tangentNormal = normalMap.rgb * 2 - 1;
	}
	if ( dot( tangentNormal, tangentNormal ) < 1e-6 ) tangentNormal = float3( 0, 0, 1 );

	Material m = Material::Init();
	m.Albedo = color.rgb * tint;
	m.Normal = Vec3TsToWsNormalized( normalize( tangentNormal ), i.vNormalWs, i.vTangentUWs, i.vTangentVWs );
	m.Roughness = g_flRoughness;
	m.Metalness = 0;
	m.AmbientOcclusion = 1;
	m.Opacity = 1;
	m.WorldTangentU = i.vTangentUWs;
	m.WorldTangentV = i.vTangentVWs;
	m.TextureCoords = uv;
	float4 shaded = ShadingModelStandard::Shade( i, m );

	if ( g_flGhost > 0 )
	{
		// Pale blue, keeping light and shadow, with a bright rim.
		float3 view = normalize( g_vCameraPositionWs.xyz - ( i.vPositionWithOffsetWs.xyz + g_vHighPrecisionLightingOffsetWs.xyz ) );
		float rim = pow( 1 - saturate( abs( dot( m.Normal, view ) ) ), 2 );
		float light = dot( shaded.rgb, float3( 0.3, 0.55, 0.15 ) );
		float3 ghost = float3( 0.30, 0.65, 1.0 ) * ( light * 1.4 + 0.08 ) + float3( 0.35, 0.8, 1.0 ) * rim * ( light * 2 + 0.6 );
		shaded.rgb = lerp( shaded.rgb, ghost, g_flGhost );
	}
	return shaded;
}
#endif
