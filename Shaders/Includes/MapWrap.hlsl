// MapWrap.hlsl
// ENGINE: horizontal map wrapping (global published by the camera controller, MapWrap in C#).
//
//   _ArchonMapWrapX                 1 when the map wraps east-west, else 0
//   bool ArchonOutsideMapX(float u) true on a wrapping map when map u (0..1) is past the map's own copy:
//                                   drawing that clips there lets the view of the map's other copy draw the rest

#ifndef ARCHON_MAP_WRAP_INCLUDED
#define ARCHON_MAP_WRAP_INCLUDED

float _ArchonMapWrapX;

bool ArchonOutsideMapX(float u)
{
    return _ArchonMapWrapX > 0.5 && (u < 0.0 || u > 1.0);
}

#endif
