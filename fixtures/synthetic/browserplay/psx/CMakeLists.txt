cmake_minimum_required(VERSION 3.21)
project(LudariumPsxFixture LANGUAGES C ASM)

psn00bsdk_add_executable(ludarium GPREL main.c)
psn00bsdk_add_cd_image(fixture fixture iso.xml DEPENDS ludarium system.cnf)
