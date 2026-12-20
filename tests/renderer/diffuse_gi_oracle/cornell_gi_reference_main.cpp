#include <algorithm>
#include <cmath>
#include <cstdint>
#include <filesystem>
#include <fstream>
#include <iomanip>
#include <iostream>
#include <string>
#include <vector>

#include "cornell_lighting_reference.h"
#include "cornell_scene.h"

namespace {

using namespace atlantis::diffuse_gi_oracle;

void writeVec3Bin(const std::filesystem::path& path, const std::vector<Vec3>& data) {
  std::ofstream f(path, std::ios::binary);
  for (const Vec3& v : data) {
    const float rgb[3] = {static_cast<float>(v.x), static_cast<float>(v.y), static_cast<float>(v.z)};
    f.write(reinterpret_cast<const char*>(rgb), sizeof(rgb));
  }
}

void writeScalarBin(const std::filesystem::path& path, const void* ptr, std::size_t bytes) {
  std::ofstream f(path, std::ios::binary);
  f.write(static_cast<const char*>(ptr), static_cast<std::streamsize>(bytes));
}

std::uint8_t linearToSrgbByte(double x) {
  const double c = std::clamp(x, 0.0, 1.0);
  const double s = c <= 0.0031308 ? c * 12.92 : 1.055 * std::pow(c, 1.0 / 2.4) - 0.055;
  return static_cast<std::uint8_t>(std::clamp(std::lround(s * 255.0), 0l, 255l));
}

void writePreviewPpm(const std::filesystem::path& path, int w, int h, const std::vector<Vec3>& img) {
  std::ofstream f(path, std::ios::binary);
  f << "P6\n" << w << " " << h << "\n255\n";
  for (const Vec3& v : img) {
    const std::uint8_t rgb[3] = {linearToSrgbByte(v.x), linearToSrgbByte(v.y), linearToSrgbByte(v.z)};
    f.write(reinterpret_cast<const char*>(rgb), 3);
  }
}

void exportView(const std::filesystem::path& dir, const std::string& name, const CornellScene& scene,
                const CornellCamera& cam, int w, int h, int spp, std::uint32_t seed,
                const SurfaceRadianceAtlas* atlas, std::ostream& json) {
  const auto buf = renderCornellSingleBounceReference(scene, cam, w, h, spp, seed, atlas);
  writeVec3Bin(dir / (name + "_direct.f32.bin"), buf.direct);
  writeVec3Bin(dir / (name + "_gi_only.f32.bin"), buf.giOnly);
  writeVec3Bin(dir / (name + "_world_normal.f32.bin"), buf.worldNormal);
  writeScalarBin(dir / (name + "_depth.f32.bin"), buf.depth.data(), buf.depth.size() * sizeof(float));
  writeScalarBin(dir / (name + "_surface_id.i32.bin"), buf.surfaceId.data(),
                 buf.surfaceId.size() * sizeof(std::int32_t));
  writePreviewPpm(dir / (name + "_direct_preview.ppm"), w, h, buf.direct);
  writePreviewPpm(dir / (name + "_gi_only_preview.ppm"), w, h, buf.giOnly);

  const auto writeVec = [&](Vec3 v) {
    json << "[" << v.x << ", " << v.y << ", " << v.z << "]";
  };
  const auto view = cam.viewMatrix();
  const auto proj = cam.projectionMatrix(static_cast<double>(w) / h);
  auto writeMat = [&](const std::array<float, 16>& m) {
    json << "[";
    for (int i = 0; i < 16; ++i) json << (i ? ", " : "") << m[i];
    json << "]";
  };

  json << "    \"" << name << "\": {\n";
  json << "      \"eye\": ";
  writeVec(cam.eye);
  json << ",\n      \"target\": ";
  writeVec(cam.target);
  json << ",\n      \"viewMatrix\": ";
  writeMat(view);
  json << ",\n      \"projectionMatrix\": ";
  writeMat(proj);
  json << ",\n      \"redWallPixels\": " << buf.giRegionMeans.redWallPixels;
  json << ",\n      \"tallBoxRedFaceMean\": ";
  writeVec(buf.giRegionMeans.tallBoxRedFace);
  json << ",\n      \"shortBoxGreenFaceMean\": ";
  writeVec(buf.giRegionMeans.shortBoxGreenFace);
  json << ",\n      \"backWallMean\": ";
  writeVec(buf.giRegionMeans.backWall);
  json << ",\n      \"floorMean\": ";
  writeVec(buf.giRegionMeans.floor);
  json << ",\n      \"ceilingMean\": ";
  writeVec(buf.giRegionMeans.ceiling);
  json << "\n    }";
}

}  // namespace

int main(int argc, char** argv) {
  std::filesystem::path outDir = "cornell_gi_ref";
  int width = 320;
  int height = 240;
  int spp = 1024;
  std::uint32_t seed = 20261220u;
  int atlasRes = 32;

  for (int i = 1; i + 1 < argc; i += 2) {
    const std::string flag = argv[i];
    if (flag == "--out") outDir = argv[i + 1];
    else if (flag == "--width") width = std::stoi(argv[i + 1]);
    else if (flag == "--height") height = std::stoi(argv[i + 1]);
    else if (flag == "--spp") spp = std::stoi(argv[i + 1]);
    else if (flag == "--seed") seed = static_cast<std::uint32_t>(std::stoul(argv[i + 1]));
    else if (flag == "--atlas-res") atlasRes = std::stoi(argv[i + 1]);
  }

  std::filesystem::create_directories(outDir);
  const CornellScene scene = makeCanonicalCornellScene();
  const SurfaceRadianceAtlas atlas = buildCornellSurfaceRadianceAtlas(scene, atlasRes);
  const SurfaceRadianceAtlas* atlasPtr = atlasRes > 0 ? &atlas : nullptr;

  std::ofstream meta(outDir / "provenance.json");
  meta << std::setprecision(7);
  meta << "{\n";
  meta << "  \"width\": " << width << ",\n";
  meta << "  \"height\": " << height << ",\n";
  meta << "  \"spp\": " << spp << ",\n";
  meta << "  \"seed\": " << seed << ",\n";
  meta << "  \"atlasResolution\": " << atlasRes << ",\n";
  meta << "  \"lightRadiance\": [" << scene.light.radiance.x << ", " << scene.light.radiance.y << ", "
       << scene.light.radiance.z << "],\n";
  meta << "  \"lightAreaM2\": " << scene.light.area() << ",\n";
  meta << "  \"views\": {\n";
  exportView(outDir, "cam_front", scene, scene.camFront, width, height, spp, seed, atlasPtr, meta);
  meta << ",\n";
  exportView(outDir, "cam_offscreen_red", scene, scene.camOffscreenRed, width, height, spp, seed + 1u, atlasPtr, meta);
  meta << "\n  }\n}\n";

  std::cout << "Exported Cornell GI references to " << outDir.string() << "\n";
  return 0;
}
